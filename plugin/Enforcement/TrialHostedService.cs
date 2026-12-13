using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SubscriptionGuard.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubscriptionGuard.Enforcement;

/// <summary>
/// The free trial: a trial account may watch for TrialPlaySeconds (one
/// hour), counted only while a video plays, on one screen at a time, only on devices that have not had another
/// trial, and only on the first device it played on; its trial also ends when its window (ExpiresUtc = the
/// window the portal sends (7 days)) passes.
/// When it ends, playback is stopped with a message and blocked through the policy switch the portal
/// itself uses (EnableMediaPlayback = false, the account stays able to sign in so the message reaches
/// it). Paying runs the portal's normal enable path, which turns playback back on.
///
/// Counted by a 10-second walk of the live sessions rather than by progress events: clients report
/// progress at very different rates (some every second, some every few minutes, some never while
/// paused), so the session's own state is the one measure all of them share. Each step adds at most
/// 30 seconds, so a session that stops reporting cannot be charged for time it did not play.
/// </summary>
public sealed class TrialHostedService : IHostedService, IDisposable
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(10);

    private readonly ISessionManager _sessions;
    private readonly IUserManager _users;
    private readonly ILogger<TrialHostedService> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _last = new();
    private readonly ConcurrentDictionary<string, DateTime> _acted = new();
    private Timer? _timer;
    private int _busy;

    public TrialHostedService(ISessionManager sessions, IUserManager users, ILogger<TrialHostedService> logger)
    {
        _sessions = sessions;
        _users = users;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnPlaybackStart;
        _timer = new Timer(_ => Tick(), null, Step, Step);
        _logger.LogInformation("SubscriptionGuard trial metering active.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        TrialState.SaveIfDirty();
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private static Dictionary<Guid, UserExpiry> TrialUsers(PluginConfiguration cfg)
    {
        var map = new Dictionary<Guid, UserExpiry>();
        foreach (var x in cfg.Expiries)
        {
            if (x.Trial && Guid.TryParse(x.UserId, out var g))
            {
                map[g] = x;
            }
        }

        return map;
    }

    /// <summary>Is this trial over? by = "time" (the hour is used) or "window" (the window the portal sends (7 days) passed).</summary>
    internal static bool IsOver(Guid userId, UserExpiry rec, PluginConfiguration cfg, DateTime now, out string by)
    {
        var use = TrialState.Get(userId);
        if (use.EndedUtc is not null)
        {
            by = use.EndedBy ?? "time";
            return true;
        }

        if (cfg.TrialPlaySeconds > 0 && use.UsedSeconds >= cfg.TrialPlaySeconds)
        {
            by = "time";
            return true;
        }

        if (DateTime.TryParse(rec.ExpiresUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var exp) && now >= exp)
        {
            by = "window";
            return true;
        }

        by = string.Empty;
        return false;
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return; // the previous walk is still running
        }

        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null || !cfg.Enabled || !cfg.TrialEnabled)
            {
                return;
            }

            var trials = TrialUsers(cfg);
            if (trials.Count == 0)
            {
                _last.Clear();
                return;
            }

            var now = DateTime.UtcNow;
            var playing = new List<(SessionInfo S, UserExpiry Rec)>();
            var step = new Dictionary<Guid, double>();
            foreach (var s in _sessions.Sessions.ToList())
            {
                if (s is null || string.IsNullOrEmpty(s.Id) || !trials.TryGetValue(s.UserId, out var rec))
                {
                    continue;
                }

                // Counted only while it plays AND its client still reports: Jellyfin itself takes a session
                // that has not checked in for 5 minutes as stopped, and a crashed app must not be charged
                // for those minutes. A client that reports rarely is undercounted, never overcounted.
                if (s.NowPlayingItem is null || (s.PlayState?.IsPaused ?? false) || now - s.LastPlaybackCheckIn > TimeSpan.FromMinutes(2))
                {
                    continue;
                }

                // The advert / a notice clip is not watching: never charged. No step clock either,
                // so the first step after it charges nothing of the clip (undercounted, never overcounted).
                if (IsClip(s.FullNowPlayingItem?.Path, cfg))
                {
                    _last.TryRemove(s.Id, out _);
                    continue;
                }

                playing.Add((s, rec));
                var add = _last.TryGetValue(s.Id, out var last) ? Math.Min((now - last).TotalSeconds, 30) : 0;
                _last[s.Id] = now;
                // once per account, not per session: a second screen that ignored its stop must not double the clock
                step[s.UserId] = Math.Max(step.GetValueOrDefault(s.UserId), add);
            }

            foreach (var (userId, add) in step)
            {
                if (add > 0)
                {
                    TrialState.AddSeconds(userId, add);
                }
            }

            // told once, when the trial ends: from then on the server enforces it (playback off = the server's end clip, the
            // accounts system's stream cut), and the server drops the account's reports, so its session still looks like it plays for ~2
            // minutes; a Stop every tick in that time would cut the end clip the customer starts
            var over = playing.Select(p => p.S.UserId).Where(u => TrialState.Get(u).EndedUtc is not null).ToHashSet();
            foreach (var (s, rec) in playing)
            {
                if (!over.Contains(s.UserId) && IsOver(s.UserId, rec, cfg, now, out var by))
                {
                    _ = EndAsync(s, by, cfg);
                }
            }

            var ids = playing.Select(p => p.S.Id).ToHashSet();
            foreach (var id in _last.Keys)
            {
                if (!ids.Contains(id))
                {
                    _last.TryRemove(id, out _);
                }
            }

            // a trial whose window passed while nobody watched ends too, so the bot can follow it up
            foreach (var (userId, rec) in trials)
            {
                if (TrialState.Get(userId).EndedUtc is null && IsOver(userId, rec, cfg, now, out var by) && by == "window")
                {
                    if (TrialState.End(userId, by))
                    {
                        _ = BlockAsync(userId, rec.Username);
                    }
                }
            }

            TrialState.SaveIfDirty();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard trial tick error");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>Is this path one of our clips (the advert, the renewal clip)? Their seconds are not watching.</summary>
    internal static bool IsClip(string? path, PluginConfiguration cfg)
        => !string.IsNullOrEmpty(path)
           && new[] { cfg.AdPrerollPath, cfg.PrerollPath }.Any(c => !string.IsNullOrWhiteSpace(c)
               && string.Equals(path, c, StringComparison.OrdinalIgnoreCase));

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        _ = Task.Run(() => HandleStartAsync(e));
    }

    private async Task HandleStartAsync(PlaybackProgressEventArgs e)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            var s = e?.Session;
            if (cfg is null || !cfg.Enabled || !cfg.TrialEnabled || s is null || string.IsNullOrEmpty(s.Id))
            {
                return;
            }

            var rec = cfg.Expiries.FirstOrDefault(x => x.Trial && Guid.TryParse(x.UserId, out var g) && g == s.UserId);
            if (rec is null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (IsOver(s.UserId, rec, cfg, now, out var by))
            {
                await EndAsync(s, by, cfg).ConfigureAwait(false);
                return;
            }

            // one trial per device (a TV or phone that already played on another trial account gets none) and
            // one device per trial (the first device the account played on). By DeviceId: see
            // TrialState for the clients whose id names the account, not the device. Neither is an end: the
            // notice header, never "time is over" (the trial may still run on its own device)
            var device = s.DeviceId ?? e!.DeviceId;
            var refused = string.IsNullOrWhiteSpace(device) ? null : TrialState.Claim(device, s.UserId);
            if (refused is not null)
            {
                _logger.LogInformation("SubscriptionGuard trial: {User} refused on {Client}: {Why}", s.UserName, s.Client,
                    refused == "device" ? "the device had another trial" : "the trial plays on another device");
                await StopAsync(s, cfg.TrialNoticeHeader, refused == "device" ? cfg.TrialDeviceText : cfg.TrialOtherDeviceText,
                    "device").ConfigureAwait(false);
                return;
            }

            // one screen
            if (_sessions.Sessions.Any(o => o is not null && o.UserId == s.UserId && o.Id != s.Id && o.NowPlayingItem is not null))
            {
                _logger.LogInformation("SubscriptionGuard trial: {User} refused a second screen ({Client})", s.UserName, s.Client);
                await StopAsync(s, cfg.TrialNoticeHeader, cfg.TrialOneScreenText, "screen").ConfigureAwait(false);
                return;
            }

            var left = Math.Max(1, (int)Math.Ceiling((cfg.TrialPlaySeconds - TrialState.Get(s.UserId).UsedSeconds) / 60.0));
            if (ShouldAct(s.Id + ":notice", TimeSpan.FromMinutes(2)))
            {
                await MessageAsync(s, cfg.TrialNoticeHeader,
                    cfg.TrialNoticeText.Replace("{minutes}", left.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
                    cfg).ConfigureAwait(false);
            }

            TrialState.SaveIfDirty();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard trial start error");
        }
    }

    private async Task EndAsync(SessionInfo s, string by, PluginConfiguration cfg)
    {
        if (TrialState.End(s.UserId, by))
        {
            _logger.LogInformation("SubscriptionGuard trial over ({By}): {User}", by, s.UserName);
            TrialState.SaveIfDirty();
            await BlockAsync(s.UserId, s.UserName).ConfigureAwait(false);
        }

        await StopAsync(s, cfg.TrialEndHeader, cfg.TrialEndText, "end").ConfigureAwait(false);
    }

    private async Task StopAsync(SessionInfo s, string header, string text, string kind)
    {
        if (!ShouldAct(s.Id + ":" + kind, TimeSpan.FromSeconds(20)))
        {
            return;
        }

        try
        {
            await _sessions.SendPlaystateCommand(string.Empty, s.Id,
                new PlaystateRequest { Command = PlaystateCommand.Stop }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SubscriptionGuard trial: stop command not taken by {Client}", s.Client);
        }

        var cfg = Plugin.Instance?.Configuration;
        if (cfg is not null)
        {
            await MessageAsync(s, header, text, cfg).ConfigureAwait(false);
        }
    }

    private async Task MessageAsync(SessionInfo s, string header, string text, PluginConfiguration cfg)
    {
        try
        {
            await _sessions.SendMessageCommand(string.Empty, s.Id,
                new MessageCommand { Header = header, Text = text, TimeoutMs = cfg.MessageTimeoutMs },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "SubscriptionGuard trial: message not taken by {Client}", s.Client);
        }
    }

    /// <summary>Blocks playback the way the portal does for an expired account, but keeps sign-in, so the
    /// message reaches the client. Never touches an account that is already blocked or disabled.</summary>
    private async Task BlockAsync(Guid userId, string? username)
    {
        try
        {
            // paid meanwhile (a sync took it off the trial list while this tick ran): its playback stays on
            var key = userId.ToString("N");
            var user = _users.GetUserById(userId);
            if (user is null || Plugin.Instance?.Configuration.Expiries.Any(x => x.Trial && x.UserId == key) != true)
            {
                return;
            }

            var dto = _users.GetUserDto(user, string.Empty);
            if (dto?.Policy is null || dto.Policy.IsDisabled || !dto.Policy.EnableMediaPlayback)
            {
                return;
            }

            dto.Policy.EnableMediaPlayback = false;
            await _users.UpdatePolicyAsync(userId, dto.Policy).ConfigureAwait(false);
            _logger.LogInformation("SubscriptionGuard trial: playback blocked for {User}", username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard trial block error");
        }
    }

    private bool ShouldAct(string key, TimeSpan window)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            if (_acted.TryGetValue(key, out var last))
            {
                if (now - last < window)
                {
                    return false;
                }

                if (_acted.TryUpdate(key, now, last))
                {
                    return true;
                }
            }
            else if (_acted.TryAdd(key, now))
            {
                return true;
            }
        }
    }
}
