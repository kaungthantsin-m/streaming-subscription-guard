using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Jellyfin.Plugin.SubscriptionGuard.Enforcement;

/// <summary>
/// Shared "this customer just saw the notice" memory.
///
/// Two independent paths can deliver the clip and neither could see the other:
///   * NoticeIntroProvider — the client asks for intros and plays it itself.
///   * PrerollHostedService — the server pushes a play command.
/// Left uncoordinated they collide in BOTH directions. Push-then-intro was the
/// visible one (a customer saw: notice, notice, content), because resuming
/// the feature makes the client request intros for it and the provider answered
/// again. Intro-then-push was the earlier one that cut a customer's film dead.
///
/// Keyed by user, not session: GetIntros only receives (item, user), and a
/// customer watching on one device is one customer either way.
/// </summary>
internal static class PrerollState
{
    private static readonly ConcurrentDictionary<Guid, DateTime> _shown = new();

    // Separate clock for the advert. Sharing _shown looks harmless and is not:
    // the maps gate BOTH paths, so an advert shown at 19:00 would suppress the
    // renewal notice until 07:00 the next morning -- silencing the one message
    // that earns money, for the sake of the one that does not.
    private static readonly ConcurrentDictionary<Guid, DateTime> _adShown = new();

    /// <summary>Long enough to cover the clip plus the client's switch to the feature.</summary>
    public const int WindowSeconds = 90;

    // The 12-hour cooldown is only worth as much as its memory. Held purely in
    // process, every Jellyfin restart handed every customer a clean slate — and
    // nightly-restart.sh restarts the server at 03:00 MMT every single night, on
    // top of any ad-hoc restart. htoohtoo took the popup three times in 2.5 hours
    // on 2026-08-08 (18:16, 19:22, 20:47) with restarts at 18:59 and 20:30 sitting
    // in the gaps. So persist it: a restart must not be a fresh start.
    // Resolved on use, not in a static initialiser: this type can be touched
    // before Plugin.Instance is assigned, and baking in the temp-dir fallback
    // would silently un-persist everything.
    private static string File_ => Path.Combine(
        Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "preroll-shown.json");

    private static int _loaded;
    private static readonly object _ioLock = new();

    private static void EnsureLoaded()
    {
        if (Interlocked.Exchange(ref _loaded, 1) == 1)
        {
            return;
        }

        try
        {
            if (!File.Exists(File_))
            {
                return;
            }

            var map = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(
                File.ReadAllText(File_));
            LoadAdMap();
            if (map is null)
            {
                return;
            }

            // Anything older than a day cannot gate anything we care about
            // (the longest window in play is the 720-minute cooldown), so drop it
            // on load rather than growing the file forever.
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var kv in map)
            {
                if (kv.Value > cutoff && Guid.TryParse(kv.Key, out var id))
                {
                    _shown[id] = kv.Value;
                }
            }
        }
        catch (Exception)
        {
            // A corrupt or unreadable file must not take the preroll down with it —
            // worst case we are back to the old in-memory-only behaviour.
        }
    }

    private static string AdFile_ => Path.Combine(
        Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "preroll-ad-shown.json");

    private static void LoadAdMap()
    {
        try
        {
            if (!File.Exists(AdFile_))
            {
                return;
            }

            var map = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(
                File.ReadAllText(AdFile_));
            if (map is null)
            {
                return;
            }

            // The advert cooldown is measured in days, not the renewal clip's
            // hours, so keep a wider tail than the 1-day cutoff used above.
            var cutoff = DateTime.UtcNow.AddDays(-14);
            foreach (var kv in map)
            {
                if (kv.Value > cutoff && Guid.TryParse(kv.Key, out var id))
                {
                    _adShown[id] = kv.Value;
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private static void SaveAdMap()
    {
        try
        {
            lock (_ioLock)
            {
                var dir = Path.GetDirectoryName(AdFile_);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = AdFile_ + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(
                    _adShown.ToDictionary(kv => kv.Key.ToString("N"), kv => kv.Value)));
                File.Move(tmp, AdFile_, true);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void Save()
    {
        SaveAdMap();
        try
        {
            lock (_ioLock)
            {
                var dir = Path.GetDirectoryName(File_);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // Write-then-rename: a restart in the middle of a write must never
                // leave a half-file behind, which is the one way this could lose
                // the whole cooldown map instead of one entry.
                var tmp = File_ + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(
                    _shown.ToDictionary(kv => kv.Key.ToString("N"), kv => kv.Value)));
                File.Move(tmp, File_, true);
            }
        }
        catch (Exception)
        {
        }
    }

    public static void MarkShown(Guid userId)
    {
        if (userId != Guid.Empty)
        {
            EnsureLoaded();
            _shown[userId] = DateTime.UtcNow;
            Save();
        }
    }


    /// <summary>Days until this customer's subscription ends, or null if unknown.</summary>
    public static int? DaysLeft(string? username)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg?.Expiries is null || string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var row = cfg.Expiries.FirstOrDefault(x =>
            string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
        if (row is null || string.IsNullOrWhiteSpace(row.ExpiresUtc))
        {
            return null;
        }

        if (!DateTime.TryParse(row.ExpiresUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var exp))
        {
            return null;
        }

        // CALENDAR days, not elapsed hours. Math.Floor on the raw difference made
        // an expiry 7.99 days away count as "7 days left", so ngelay — whose
        // subscription ends on the 16th, eight days out — was served the renewal
        // clip on the 8th. The portal, the reminder crons and the operator all
        // count calendar days; the plugin has to agree or the window means two
        // different things in two places.
        //
        // Ceiling, not exp.Date - UtcNow.Date. ExpiresUtc is the exact instant
        // service ends (00:00 Yangon on expire_date = 17:30Z the day before), so
        // rounding UP the remaining time gives the Yangon calendar-day count at
        // EVERY hour. Comparing .Date to .Date instead counted in UTC days, which
        // read one high for the 6.5 hours between 00:00 and 06:30 Yangon — every
        // night, for everyone.
        return (int)Math.Ceiling((exp - DateTime.UtcNow).TotalDays);
    }

    /// <summary>Should this customer see the clip at all?
    ///
    /// Lives here because BOTH paths must apply it. The intro provider shipped
    /// without any window check, so while the push path was correctly limited to
    /// customers expiring within PrerollDays, the intro path served the renewal
    /// clip to EVERYONE whose client asked — 107 distinct customers in 24h
    /// against 80 actually expiring. Customers with weeks left were being told
    /// to renew.</summary>
    /// <summary>Which clip a customer should see, if any.</summary>
    public enum ClipKind
    {
        /// <summary>Nothing to show.</summary>
        None,

        /// <summary>Subscription is inside the renewal window.</summary>
        Renewal,

        /// <summary>Everyone else, when the advert is enabled.</summary>
        Ad,

        /// <summary>A free-trial account, when TrialAdEnabled: the advert before every title, on every app.</summary>
        TrialAd,
    }

    /// <summary>Pick the clip for this customer.
    ///
    /// Renewal ALWAYS beats the advert. The renewal window is small (7 days) and
    /// the message is worth money; the advert is the default for the other ~92%
    /// of the base. Getting this precedence backwards would trade renewals for
    /// impressions.</summary>
    public static ClipKind Select(string? username)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return ClipKind.None;
        }

        // A free-trial account gets the trial notice (TrialHostedService), never the renewal clip (its
        // 7-day window would always read as "about to expire"). The advert only with TrialAdEnabled, then before
        // every title while the trial runs; its seconds are not charged (TrialHostedService.IsClip).
        var trial = string.IsNullOrWhiteSpace(username) ? null : cfg.Expiries.FirstOrDefault(x => x.Trial
            && string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
        if (trial is not null)
        {
            return cfg.TrialAdEnabled && !string.IsNullOrWhiteSpace(cfg.AdPrerollPath)
                && Guid.TryParse(trial.UserId, out var tid) && TrialState.Get(tid).EndedUtc is null
                ? ClipKind.TrialAd
                : ClipKind.None;
        }

        if (Eligible(username))
        {
            return ClipKind.Renewal;
        }

        if (cfg.AdPrerollEnabled && !string.IsNullOrWhiteSpace(cfg.AdPrerollPath))
        {
            return ClipKind.Ad;
        }

        return ClipKind.None;
    }

    /// <summary>May the ADVERT play on this app and device (AdPrerollClients / AdPrerollExcludeDevices)? The renewal
    /// notice is not filtered: it is worth money on every client.</summary>
    public static bool AdAllowedOn(string? client, string? deviceName)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return false;
        }

        static string[] Split(string? s) =>
            (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static bool Has(string? value, string[] parts) =>
            !string.IsNullOrEmpty(value) && parts.Any(p => value.Contains(p, StringComparison.OrdinalIgnoreCase));

        var clients = Split(cfg.AdPrerollClients);
        return (clients.Length == 0 || Has(client, clients)) && !Has(deviceName, Split(cfg.AdPrerollExcludeDevices));
    }

    /// <summary>Clip path, runtime and cooldown for the chosen kind.</summary>
    public static (string Path, int Seconds, int CooldownMinutes) ClipFor(ClipKind kind)
    {
        var cfg = Plugin.Instance!.Configuration;
        return kind switch
        {
            ClipKind.Ad => (cfg.AdPrerollPath, cfg.AdPrerollClipSeconds, cfg.AdPrerollCooldownMinutes),
            ClipKind.TrialAd => (cfg.AdPrerollPath, cfg.AdPrerollClipSeconds, 0),     // every title
            _ => (cfg.PrerollPath, cfg.PrerollClipSeconds, cfg.PrerollCooldownMinutes),
        };
    }

    public static void MarkShown(Guid userId, ClipKind kind)
    {
        if (userId == Guid.Empty)
        {
            return;
        }

        if (kind == ClipKind.Ad)
        {
            EnsureLoaded();
            _adShown[userId] = DateTime.UtcNow;
            Save();
            return;
        }

        MarkShown(userId);
    }

    public static bool ShownWithin(Guid userId, int seconds, ClipKind kind)
    {
        if (kind != ClipKind.Ad)
        {
            return ShownWithin(userId, seconds);
        }

        if (userId == Guid.Empty || seconds <= 0)
        {
            return false;
        }

        EnsureLoaded();
        return _adShown.TryGetValue(userId, out var at)
               && (DateTime.UtcNow - at).TotalSeconds < seconds;
    }

    public static bool Eligible(string? username)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return false;
        }

        if (cfg.PrerollAllUsers)
        {
            return true;
        }

        var d = DaysLeft(username);
        return d is not null && d.Value >= 0 && d.Value <= cfg.PrerollDays;
    }


    /// <summary>True if the clip was shown to this user within N seconds.</summary>
    public static bool ShownWithin(Guid userId, int seconds)
    {
        if (userId == Guid.Empty || seconds <= 0)
        {
            return false;
        }

        EnsureLoaded();
        return _shown.TryGetValue(userId, out var at)
               && (DateTime.UtcNow - at).TotalSeconds < seconds;
    }

    public static bool RecentlyShown(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return false;
        }

        EnsureLoaded();
        if (!_shown.TryGetValue(userId, out var at))
        {
            return false;
        }

        // Pure read. This used to evict the entry once the 90s window passed, which
        // was harmless while only the intro path read _shown — but the push path now
        // enforces its 12-hour cooldown from the same map, so evicting here would
        // have handed that path a clean slate 90 seconds in and put the double-play
        // straight back. The map is one timestamp per customer; it needs no pruning.
        return (DateTime.UtcNow - at).TotalSeconds < WindowSeconds;
    }
}
