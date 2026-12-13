using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.SubscriptionGuard.Enforcement;

/// <summary>What one trial account has used: seconds watched, and when (and why) its trial ended.</summary>
public readonly record struct TrialUse(int UsedSeconds, DateTime? EndedUtc, string? EndedBy);

/// <summary>
/// The free-trial ledger (one hour of watching, one screen, once per person and per
/// device). "Device" is the client's DeviceId: Jellyfin for Android TV (and Dune Lite) hash the signed-in account into it
/// (40-hex ids, never shared by two accounts on the live server, 2026-12-03), so on those clients a second trial account
/// looks like a new device and only the bot's one-trial-per-person check holds; web, webOS, Tizen, Streamyfin and the
/// Android phone app send one id per browser or install. Kept on disk next to the plugin's other state: Jellyfin restarts every night, and a restart
/// must not give anyone a fresh hour. Write-then-rename, as PrerollState does, so a restart in the
/// middle of a write never leaves half a file.
/// </summary>
public static class TrialState
{
    private sealed class Row
    {
        public double S { get; set; }

        public DateTime? E { get; set; }

        public string? B { get; set; }
    }

    private sealed class Doc
    {
        public Dictionary<string, Row> Use { get; set; } = new();

        /// <summary>Jellyfin DeviceId -> the trial account that first played on it.</summary>
        public Dictionary<string, string> Dev { get; set; } = new();

        /// <summary>Trial account -> the Jellyfin DeviceId it first played on (2026-12-03: one device per trial).</summary>
        public Dictionary<string, string> Acc { get; set; } = new();
    }

    private static readonly object _lock = new();
    private static Doc? _doc;
    private static bool _dirty;

    // Resolved on use, not in a static initialiser: this type can be touched before Plugin.Instance is
    // assigned (PrerollState learned this the hard way).
    private static string File_ => Path.Combine(
        Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "trial-usage.json");

    private static Doc Load()
    {
        if (_doc is not null)
        {
            return _doc;
        }

        try
        {
            _doc = File.Exists(File_) ? JsonSerializer.Deserialize<Doc>(File.ReadAllText(File_)) : null;
        }
        catch (Exception)
        {
            _doc = null; // a damaged file must not stop playback for everyone: start a new ledger
        }

        return _doc ??= new Doc();
    }

    private static string Key(Guid userId) => userId.ToString("N");

    public static TrialUse Get(Guid userId)
    {
        lock (_lock)
        {
            return Load().Use.TryGetValue(Key(userId), out var r)
                ? new TrialUse((int)Math.Floor(r.S), r.E, r.B)
                : default;
        }
    }

    /// <summary>Adds watched seconds; returns the new total.</summary>
    public static double AddSeconds(Guid userId, double seconds)
    {
        lock (_lock)
        {
            var use = Load().Use;
            if (!use.TryGetValue(Key(userId), out var r))
            {
                use[Key(userId)] = r = new Row();
            }

            if (r.E is null && seconds > 0)
            {
                r.S += seconds;
                _dirty = true;
            }

            return r.S;
        }
    }

    /// <summary>Marks the trial as over (by "time" or "window"); false when it already was.</summary>
    public static bool End(Guid userId, string by)
    {
        lock (_lock)
        {
            var use = Load().Use;
            if (!use.TryGetValue(Key(userId), out var r))
            {
                use[Key(userId)] = r = new Row();
            }

            if (r.E is not null)
            {
                return false;
            }

            r.E = DateTime.UtcNow;
            r.B = by;
            _dirty = true;
            return true;
        }
    }

    /// <summary>May this trial account play on this device? One trial per device, one device per trial
    /// One device per trial: the first device an account plays on becomes its own, and the device the account's.
    /// Returns null when it may, else why not: "device" (the device had another trial account) or "account"
    /// (the account plays on another device). A refusal claims nothing.</summary>
    public static string? Claim(string deviceId, Guid userId)
    {
        lock (_lock)
        {
            var doc = Load();
            var me = Key(userId);
            doc.Acc ??= new();
            if (doc.Dev.TryGetValue(deviceId, out var owner) && owner != me)
            {
                return "device";
            }

            if (doc.Acc.TryGetValue(me, out var mine) && mine != deviceId)
            {
                return "account";
            }

            if (owner is null || mine is null)
            {
                doc.Dev[deviceId] = me;
                doc.Acc[me] = deviceId;
                _dirty = true;
            }

            return null;
        }
    }

    /// <summary>Frees a trial account's device lock (an administrator, e.g. after a reinstall gave its device a new id):
    /// the next device it plays on becomes its own. The devices it played on keep their mark, so one trial per device
    /// stays. False when it had no lock.</summary>
    public static bool Release(Guid userId)
    {
        lock (_lock)
        {
            var doc = Load();
            doc.Acc ??= new();
            if (!doc.Acc.Remove(Key(userId)))
            {
                return false;
            }

            _dirty = true;
            return true;
        }
    }

    public static void SaveIfDirty()
    {
        lock (_lock)
        {
            if (!_dirty || _doc is null)
            {
                return;
            }

            try
            {
                var dir = Path.GetDirectoryName(File_);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = File_ + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_doc));
                File.Move(tmp, File_, true);
                _dirty = false;
            }
            catch (Exception)
            {
                // kept dirty: the next tick tries again
            }
        }
    }

    /// <summary>For tests: forget everything held in memory (the file is left alone).</summary>
    internal static void ResetForTests()
    {
        lock (_lock)
        {
            _doc = null;
            _dirty = false;
        }
    }

    internal static IReadOnlyCollection<string> DevicesOf(Guid userId)
    {
        lock (_lock)
        {
            return Load().Dev.Where(kv => kv.Value == Key(userId)).Select(kv => kv.Key).ToArray();
        }
    }
}
