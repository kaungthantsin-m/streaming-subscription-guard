using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubscriptionGuard.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubscriptionGuard.Enforcement;

/// <summary>
/// Plays a renewal clip in front of the content, for users whose subscription is
/// nearly up.
///
/// Why not the intro API: Jellyfin's IIntroProvider only fires if the CLIENT asks
/// for intros, and none of the clients here do — six hours of logs across 26
/// sessions (Jellyfin Android TV, Streamyfin, Web, Tizen, WebOS, Moonfin) showed
/// zero /Intros requests. Cinema Mode was dropped from the web client in 10.9 and
/// the third-party apps never had it.
///
/// So instead of waiting to be asked, this drives the client: when an expiring
/// user starts something, it issues a PLAY command for a two-item queue —
/// [clip, what they chose] — which every remote-controllable client honours.
/// The clip runs, then their content follows automatically.
/// </summary>
public sealed class PrerollHostedService : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly ILibraryManager _library;
    private readonly ILogger<PrerollHostedService> _logger;

    // The resume command we send ourselves raises PlaybackStart just like a real
    // one. A time window was the wrong guard for that — the clip plus the client's
    // switch took 92 seconds against a 90-second window, so the content re-triggered
    // its own preroll and the customer never got past the clip. Match the exact item
    // we resumed instead: definite, not a race. sessionId -> (itemId, when).
    private readonly ConcurrentDictionary<string, (Guid Item, DateTime When)> _resumed = new();

    // What the customer actually asked for, held while the clip plays so it can
    // be resumed afterwards: sessionId -> (itemId, positionTicks).
    private readonly ConcurrentDictionary<string, (Guid Item, long Ticks)> _pending = new();

    public PrerollHostedService(ISessionManager sessions, ILibraryManager library,
        ILogger<PrerollHostedService> logger)
    {
        _sessions = sessions;
        _library = library;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _sessions.PlaybackStart += OnPlaybackStart;
        _sessions.PlaybackStopped += OnPlaybackStopped;
        _logger.LogInformation("SubscriptionGuard preroll active (PlaybackStart queue injection).");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        _sessions.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        _ = Task.Run(() => HandleAsync(e));
    }

    private async Task HandleAsync(PlaybackProgressEventArgs e)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null || !cfg.Enabled || !cfg.PrerollEnabled)
            {
                return;
            }

            var session = e.Session;
            var item = e.Item;
            if (session is null || item is null || item.Path is null)
            {
                return;
            }

            // Which clip applies is decided per-customer further down, but BOTH
            // clips must be excluded from prerolling themselves, so collect the
            // paths before the eligibility checks.
            var renewPath = cfg.PrerollPath;
            var adPath = cfg.AdPrerollPath;

            // Never preroll the preroll. This is also the only reliable proof that a
            // client honoured the play command, so record it.
            var isRenewClip = !string.IsNullOrWhiteSpace(renewPath)
                && string.Equals(item.Path, renewPath, StringComparison.OrdinalIgnoreCase);
            var isAdClip = !string.IsNullOrWhiteSpace(adPath)
                && string.Equals(item.Path, adPath, StringComparison.OrdinalIgnoreCase);
            if (isRenewClip || isAdClip)
            {
                _clipStarted[session.Id] = DateTime.UtcNow;
                PrerollState.MarkShown(session.UserId,
                    isAdClip ? PrerollState.ClipKind.Ad : PrerollState.ClipKind.Renewal);
                return;
            }

            var userId = session.UserId;
            if (userId == Guid.Empty)
            {
                return;
            }

            // Is this playback one WE started to resume their content? If so it is
            // not a fresh choice and must not be prerolled again.
            // Keep the marker for its full life instead of consuming it on the
            // first match: Streamyfin raises PlaybackStart more than once for a
            // single playback (transcode start, seek), and consuming it meant the
            // second event looked like a fresh choice and got its own clip —
            // Anikuu saw "What Happens in Helmand" prerolled twice, 23s apart.
            if (_resumed.TryGetValue(session.Id, out var res)
                && res.Item == item.Id
                && (DateTime.UtcNow - res.When).TotalMinutes < 5)
            {
                _logger.LogDebug("Skipping preroll — already showed one for {Item}", item.Id);
                return;
            }

            // Everyone sees this now. It is no longer an expiry warning — it is the
            // notice telling customers where to reach us, and a customer who never
            // expires still needs the new Page. DaysLeft is kept only for the log.
            // Shared with the intro path — one rule, one place. They diverged once
            // (the intro path had no window at all) and customers with weeks left
            // were told to renew.
            var days = PrerollState.DaysLeft(session.UserName);
            var kind = PrerollState.Select(session.UserName);
            if (kind == PrerollState.ClipKind.None)
            {
                return;
            }

            // The advert is for Android TV and Android phones only.
            if (kind == PrerollState.ClipKind.Ad && !PrerollState.AdAllowedOn(session.Client, session.DeviceName))
            {
                return;
            }

            var (path, clipSecondsCfg, cooldownMinutes) = PrerollState.ClipFor(kind);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            // Shared clock, not a private one. This path used to keep its own
            // _lastShown, which nothing else wrote — so when the CLIENT played the
            // clip as an intro (the common case) this path's clock stayed unarmed
            // and it pushed the notice again well inside the cooldown. One customer
            // got it twice 53 minutes apart; another got it twice
            // 19 seconds apart, then the popup on top.
            if (cooldownMinutes > 0
                && PrerollState.ShownWithin(userId, cooldownMinutes * 60, kind))
            {
                return;
            }

            // Loop guard, independent of the cooldown.
            //
            // _resumed only suppresses repeats when the clip actually PLAYED — it is
            // set by ResumeAsync. A client that ignores the play command never
            // resumes, so on that path nothing was suppressing anything, and with
            // PrerollCooldownMinutes=0 every repeated PlaybackStart for the SAME item
            // (transcode restart, seek, a stalling stream) would queue another clip.
            // That is exactly the shape of the 2026-08-06 incident, where one
            // customer was prerolled on six titles in a row while playback kept
            // dying. Same session + same item within the window = never twice,
            // however the client behaves. Different videos are unaffected, so
            // "every video" still holds.
            // The client may have played the clip ITSELF, as an intro. NoticeIntroProvider
            // hands it to clients that ask, they play it, and then the feature starts —
            // which arrives here as an ordinary PlaybackStart. _resumed does not cover
            // that case (it is only set when WE resume), so the push path used to fire
            // on top of the client's own intro and cut the feature dead:
            //   notice -> movie (1s) -> notice -> movie (3s) -> notice ...
            // A customer could not watch a film at all. If the clip played on
            // this session moments ago, the customer has already seen it — say nothing.
            if (_clipStarted.TryGetValue(session.Id, out var shown)
                && (DateTime.UtcNow - shown).TotalSeconds < ClipJustPlayedSeconds)
            {
                _logger.LogInformation(
                    "Preroll skipped — client played the clip itself {Secs}s ago for {User} on {Client}",
                    (int)(DateTime.UtcNow - shown).TotalSeconds, session.UserName, session.Client);
                return;
            }

            var loopKey = session.Id + ":" + item.Id.ToString("N");
            var now = DateTime.UtcNow;
            if (_lastForItem.TryGetValue(loopKey, out var seen)
                && (now - seen).TotalMinutes < LoopGuardMinutes)
            {
                _logger.LogInformation(
                    "Preroll suppressed (loop guard) for {User} on {Client} — {Item} already queued {Secs}s ago",
                    session.UserName, session.Client, item.Name, (int)(now - seen).TotalSeconds);
                return;
            }

            _lastForItem[loopKey] = now;

            // Bound the map: sessions and items churn, and this lives for the life
            // of the process.
            if (_lastForItem.Count > 5000)
            {
                foreach (var stale in _lastForItem
                             .Where(kv => (now - kv.Value).TotalMinutes > LoopGuardMinutes * 4)
                             .Select(kv => kv.Key).ToList())
                {
                    _lastForItem.TryRemove(stale, out _);
                }
            }

            var clip = ResolveClip(cfg, path);
            if (clip is null)
            {
                _logger.LogWarning("Preroll clip not resolvable: {Path}", path);
                return;
            }

            PrerollState.MarkShown(userId, kind);

            _pending[session.Id] = (item.Id, e.PlaybackPositionTicks ?? 0);

            // Do NOT depend on the client reporting that the clip ended. Streamyfin
            // reaches the last frame and simply sits there without sending a stop,
            // so a stop-driven resume leaves the customer staring at a frozen clip.
            // Drive it from the clip's own runtime instead; PlaybackStopped stays
            // wired as an earlier trigger for clients that DO report, and whichever
            // arrives first wins because ResumeAsync removes the pending entry.
            // Operator override first: the item cannot be re-probed (it is outside
            // any library), so its RunTimeTicks can lag the file on disk.
            var clipSeconds = clipSecondsCfg > 0
                ? clipSecondsCfg
                : clip.RunTimeTicks.HasValue
                    ? (int)TimeSpan.FromTicks(clip.RunTimeTicks.Value).TotalSeconds
                    : ClipFallbackSeconds;
            var sid = session.Id;
            var queuedAt = DateTime.UtcNow;
            var daysLeft = days ?? -1;
            _ = Task.Run(async () =>
            {
                // Wait for the clip to actually START, then time from there.
                //
                // This used to sleep clipSeconds+2 from queuedAt — a stamp taken
                // BEFORE the play command was even sent. Measured client startup is
                // 1.9–9.6s, so most of the 14s budget was spent before the clip
                // appeared, and the clip got cut off mid-way (7.1s of 12 on Tizen).
                //
                // Worse, when startup ran past the deadline the honour-check
                // misfired: one customer's Android phone was judged "did not obey",
                // the pending resume was dropped and the popup sent — and then the
                // client DID play the clip, with nothing left to resume the episode.
                // He got the popup, the clip, and lost his show.
                //
                // Did the client obey at all? Jellyfin Android TV accepts the play
                // command and ignores it. Nothing can force a client to play what it
                // won't, so after 30s fall back to the words as an on-screen message,
                // which Android TV does render.
                DateTime started;
                var deadline = queuedAt.AddSeconds(HonourDeadlineSeconds);
                while (!(_clipStarted.TryGetValue(sid, out started) && started >= queuedAt))
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        // Their content never stopped, so there is nothing to resume — and
                        // sending a play command now could restart what they are watching.
                        _pending.TryRemove(sid, out _);
                        if (kind == PrerollState.ClipKind.Renewal)
                        {
                            await MessageFallbackAsync(sid, daysLeft).ConfigureAwait(false);
                        }

                        return;
                    }

                    await Task.Delay(500).ConfigureAwait(false);
                }

                var remaining = started.AddSeconds(clipSeconds + 1) - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining).ConfigureAwait(false);
                }

                await ResumeAsync(sid, "timer").ConfigureAwait(false);
            });

            await _sessions.SendPlayCommand(
                string.Empty,
                session.Id,
                new PlayRequest
                {
                    ItemIds = new[] { clip.Id },
                    PlayCommand = PlayCommand.PlayNow,
                    StartPositionTicks = 0,
                    ControllingUserId = userId,
                },
                CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation(
                "{Kind} preroll queued for {User} ({Days}d left) on {Client} before {Item}",
                kind, session.UserName, days, session.Client, item.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Preroll injection failed");
        }
    }

    /// <summary>Clip reported as stopped — resume early if the client bothered to say so.</summary>
    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        var path = Plugin.Instance?.Configuration?.PrerollPath;
        var session = e.Session;
        var item = e.Item;
        if (session is null || item is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return;         // ordinary playback ending — leave any pending resume alone
        }

        _ = Task.Run(() => ResumeAsync(session.Id, "stopped"));
    }

    /// <summary>Start what the customer originally chose. Safe to call twice —
    /// the pending entry is removed atomically, so only the first caller acts.</summary>
    private async Task ResumeAsync(string sessionId, string trigger)
    {
        try
        {
            if (!_pending.TryRemove(sessionId, out var want))
            {
                return;
            }

            var session = _sessions.Sessions.FirstOrDefault(x => x.Id == sessionId);
            if (session is null)
            {
                return;     // customer closed the app during the clip
            }

            // Has the customer moved on? The resume is a force-play of whatever they
            // picked before the clip, and it fires on a timer with no idea what the
            // session is doing now. If they abandoned that title during the clip and
            // started something else, this would drag them back to the old one.
            // Playing the clip itself is the normal case and must pass through.
            // BOTH clip paths count as "the preroll is still on screen". This
            // compared only PrerollPath, so once the AD clip existed (2026-08-18)
            // every ad-prerolled session looked like the customer had wandered off
            // to something else -- the resume was dropped and their show never
            // started. A customer reported it as "buffering / app won't load":
            // 10 dropped resumes in the first four hours.
            var cfg2 = Plugin.Instance?.Configuration;
            var np = session.FullNowPlayingItem;
            var npIsClip = np is not null && (
                (!string.IsNullOrWhiteSpace(cfg2?.PrerollPath)
                 && string.Equals(np.Path, cfg2!.PrerollPath, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(cfg2?.AdPrerollPath)
                    && string.Equals(np.Path, cfg2!.AdPrerollPath, StringComparison.OrdinalIgnoreCase)));
            if (np is not null && np.Id != want.Item && !npIsClip)
            {
                _logger.LogInformation(
                    "Preroll resume dropped — {User} moved on to {Item}", session.UserName, np.Name);
                return;
            }

            _resumed[sessionId] = (want.Item, DateTime.UtcNow);

            await _sessions.SendPlayCommand(
                string.Empty,
                sessionId,
                new PlayRequest
                {
                    ItemIds = new[] { want.Item },
                    PlayCommand = PlayCommand.PlayNow,
                    StartPositionTicks = want.Ticks,
                    ControllingUserId = session.UserId,
                },
                CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation("Preroll done ({Trigger}) — starting {Item} for {User}",
                trigger, want.Item, session.UserName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start content after preroll");
        }
    }

    /// <summary>The clip as a playable item. Prefer the id we stored, then a scanned copy if one
    /// still exists, else register it ourselves with NO parent — the trick from the old
    /// dkanada/jellyfin-plugin-intros, and the only way to get an item Jellyfin will play but
    /// will not list. A scanned clip is a public one: customers could search it up.</summary>
    private BaseItem? ResolveClip(PluginConfiguration cfg, string path)
    {
        if (cfg.PrerollItemId != Guid.Empty)
        {
            var known = _library.GetItemById(cfg.PrerollItemId);
            if (known is not null
                && string.Equals(known.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        var scanned = _library.FindByPath(path, false);
        if (scanned is not null)
        {
            cfg.PrerollItemId = scanned.Id;
            Plugin.Instance?.SaveConfiguration();
            return scanned;
        }

        var video = new Video
        {
            Id = Guid.NewGuid(),
            Path = path,
            Name = System.IO.Path.GetFileNameWithoutExtension(path),

            // No metadata refresh will run on an item nothing owns, so give it a runtime —
            // the resume timer is driven from it.
            RunTimeTicks = TimeSpan.FromSeconds(
                cfg.PrerollClipSeconds > 0 ? cfg.PrerollClipSeconds : ClipFallbackSeconds).Ticks,
        };

        _library.CreateItem(video, null);
        cfg.PrerollItemId = video.Id;
        Plugin.Instance?.SaveConfiguration();
        _logger.LogInformation("Preroll clip registered as an unlisted item ({Id})", video.Id);
        return video;
    }

    private const int ClipFallbackSeconds = 8;

    /// <summary>Same words as the clip, for clients that won't play it. Not throttled —
    /// the operator's requirement is that an expiring customer sees this on every play.</summary>
    private async Task MessageFallbackAsync(string sessionId, int days)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            var session = _sessions.Sessions.FirstOrDefault(x => x.Id == sessionId);
            if (cfg is null || session is null)
            {
                return;
            }

            // The clip may now play before every video, but this popup interrupts
            // the picture — it keeps its own throttle. Showing it on every play is
            // what made a customer abandon six titles in a row on 2026-08-06.
            if (cfg.PrerollFallbackCooldownMinutes > 0)
            {
                var uid = session.UserId;
                if (_lastFallback.TryGetValue(uid, out var prev)
                    && (DateTime.UtcNow - prev).TotalMinutes < cfg.PrerollFallbackCooldownMinutes)
                {
                    return;
                }

                _lastFallback[uid] = DateTime.UtcNow;
            }

            await _sessions.SendMessageCommand(
                string.Empty,
                sessionId,
                new MessageCommand
                {
                    Header = cfg.PrerollMessageHeader,
                    Text = cfg.PrerollMessageText,
                    TimeoutMs = cfg.MessageTimeoutMs,
                },
                CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation(
                "Preroll fallback message → {User} ({Days}d left) on {Client} (clip not honoured)",
                session.UserName, days, session.Client);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Preroll fallback message failed");
        }
    }

    // sessionId -> when the clip itself last started playing on that session.
    private static readonly ConcurrentDictionary<string, DateTime> _clipStarted = new();

    private const int LoopGuardMinutes = 5;
    // How long to wait for a client to honour the play command before giving up on
    // it and sending the words instead. Generous: measured startup runs to ~10s on
    // a loaded phone, and being wrong here costs the customer their show.
    private const int HonourDeadlineSeconds = 30;
    // Clip runtime (8s) plus slack for the client to switch to the feature.
    private const int ClipJustPlayedSeconds = 90;
    private static readonly ConcurrentDictionary<string, DateTime> _lastForItem = new();
    private static readonly ConcurrentDictionary<Guid, DateTime> _lastFallback = new();

    // A private DaysLeft used to live here, still carrying the Math.Floor bug that
    // PrerollState.DaysLeft was fixed for. It had no callers, but any future
    // unqualified DaysLeft(...) written in this file would have bound to it
    // silently, with no compiler warning. Use PrerollState.DaysLeft.
}
