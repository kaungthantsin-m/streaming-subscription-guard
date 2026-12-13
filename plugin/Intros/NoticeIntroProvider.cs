using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubscriptionGuard.Intros;

/// <summary>
/// Serves the notice clip through Jellyfin's intro API.
///
/// This was removed on 2026-08-06 on bad evidence. The reasoning then was that
/// no client ever asks for intros, based on grepping the server journal for
/// "/Intros" and finding nothing — but Jellyfin does not log request paths at
/// the default level, so that search could never have found anything. The claim
/// was untestable, not disproved.
///
/// The Android TV client source settles it: SdkPlaybackHelper calls
/// api.userLibraryApi.getIntros(mainItem.id) and PREPENDS the result to its own
/// playback queue, gated by cinemaModeEnabled — which defaults to true. That is
/// the one client that ignores the PlayCommand path entirely (0 of 9 asks), and
/// it accounts for ~42% of concurrent streams here.
///
/// Known limit: in that client only the `else` branch adds intros. EPISODE,
/// SERIES and SEASON playback skip them, so on Android TV this reaches movies
/// but not episodes. The PlayCommand path still covers the other clients.
///
/// Costs nothing when unused: a client that never asks never gets called.
/// </summary>
public class NoticeIntroProvider : IIntroProvider
{
    private readonly ILibraryManager _library;
    private readonly ISessionManager _sessions;
    private readonly ILogger<NoticeIntroProvider> _logger;

    public NoticeIntroProvider(ILibraryManager library, ISessionManager sessions, ILogger<NoticeIntroProvider> logger)
    {
        _library = library;
        _sessions = sessions;
        _logger = logger;
    }

    public string Name => "Subscription Notice";

    public Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
    {
        var empty = Task.FromResult<IEnumerable<IntroInfo>>(Array.Empty<IntroInfo>());
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null || !cfg.Enabled || !cfg.PrerollEnabled)
            {
                return empty;
            }

            // Neither clip may introduce itself.
            foreach (var self in new[] { cfg.PrerollPath, cfg.AdPrerollPath })
            {
                if (!string.IsNullOrWhiteSpace(self)
                    && string.Equals(item?.Path, self, StringComparison.OrdinalIgnoreCase))
                {
                    return empty;
                }
            }

            // Same audience rule as the push path, and the same precedence:
            // renewal beats advert. Without this the intro path served the
            // renewal clip to every customer whose client asked for intros,
            // regardless of how long they had left.
            var kind = Enforcement.PrerollState.Select(user?.Username);
            if (kind == Enforcement.PrerollState.ClipKind.None)
            {
                return empty;
            }

            // The advert is for Android TV and Android phones only. An intro request carries no
            // client, so judge by the user's most recently active session -- the one asking.
            if (kind == Enforcement.PrerollState.ClipKind.Ad)
            {
                var asking = user is null
                    ? null
                    : _sessions.Sessions.Where(x => x.UserId == user.Id).OrderByDescending(x => x.LastActivityDate).FirstOrDefault();
                if (asking is null || !Enforcement.PrerollState.AdAllowedOn(asking.Client, asking.DeviceName))
                {
                    return empty;
                }
            }

            var (path, _, cooldownMinutes) = Enforcement.PrerollState.ClipFor(kind);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return empty;
            }

            // Repeat limit, per clip type -- the advert's cooldown is days, the
            // renewal notice's is hours.
            if (cooldownMinutes > 0 && user is not null
                && Enforcement.PrerollState.ShownWithin(user.Id, cooldownMinutes * 60, kind))
            {
                return empty;
            }

            // Already seen it moments ago? Then this request is almost certainly the
            // client asking for intros on content the push path just resumed, and
            // answering would play the notice a second time in a row.
            if (user is not null && Enforcement.PrerollState.RecentlyShown(user.Id))
            {
                _logger.LogInformation(
                    "Intro withheld — {User} saw the notice within the last {Secs}s",
                    user.Username, Enforcement.PrerollState.WindowSeconds);
                return empty;
            }

            var clip = ResolveClip(cfg, path);
            if (clip is null)
            {
                return empty;
            }

            // Logged at Information deliberately: the whole reason this was wrongly
            // dropped is that nobody could see whether clients were asking.
            _logger.LogInformation(
                "{Kind} intro served to {User} before {Item}",
                kind, user?.Username ?? "?", item?.Name ?? "?");

            if (user is not null)
            {
                Enforcement.PrerollState.MarkShown(user.Id, kind);
            }

            return Task.FromResult<IEnumerable<IntroInfo>>(
                new[] { new IntroInfo { ItemId = clip.Id, Path = path } });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intro lookup failed");
            return empty;
        }
    }

    public IEnumerable<string> GetAllIntroFiles()
    {
        var path = Plugin.Instance?.Configuration?.PrerollPath;
        return string.IsNullOrWhiteSpace(path) || !File.Exists(path)
            ? Array.Empty<string>()
            : new[] { path };
    }

    /// <summary>Same resolution the PlayCommand path uses: prefer the stored id, fall
    /// back to a scanned copy, else register the clip as an item with no parent.</summary>
    private BaseItem? ResolveClip(Configuration.PluginConfiguration cfg, string path)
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
            // Honour the operator's setting, same as the push path. Hardcoded 8s
            // here would bake the old clip's length into the item permanently if
            // this path is the one that registers it.
            RunTimeTicks = TimeSpan.FromSeconds(
                cfg.PrerollClipSeconds > 0 ? cfg.PrerollClipSeconds : 8).Ticks,
        };
        _library.CreateItem(video, null);
        cfg.PrerollItemId = video.Id;
        Plugin.Instance?.SaveConfiguration();
        _logger.LogInformation("Notice clip registered as an unlisted item ({Id})", video.Id);
        return video;
    }
}
