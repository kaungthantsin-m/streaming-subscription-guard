// Checks of the free-trial rules (2026-12-03) against the built plugin, with stand-ins for Jellyfin's services
// (System.Reflection.DispatchProxy, no mocking library). Jellyfin's own DLLs load from /usr/lib/jellyfin/bin.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SubscriptionGuard;
using Jellyfin.Plugin.SubscriptionGuard.Api;
using Jellyfin.Plugin.SubscriptionGuard.Configuration;
using Jellyfin.Plugin.SubscriptionGuard.Enforcement;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Logging.Abstractions;

AppDomain.CurrentDomain.AssemblyResolve += (_, a) =>
{
    var p = Path.Combine("/usr/lib/jellyfin/bin", new AssemblyName(a.Name).Name + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
};
TrialCheck.Run();

public class Fake : DispatchProxy
{
    public Func<MethodInfo, object?[], object?> F = (_, _) => null;

    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        var r = F(m!, a ?? []);
        if (r is null && m!.ReturnType == typeof(Task)) return Task.CompletedTask;
        if (r is null && m!.ReturnType.IsValueType && m.ReturnType != typeof(void)) return Activator.CreateInstance(m.ReturnType);
        return r;
    }

    public static T Make<T>(Func<MethodInfo, object?[], object?> f)
    {
        var p = DispatchProxy.Create<T, Fake>()!;
        ((Fake)(object)p).F = f;
        return p;
    }
}

public static class TrialCheck
{
    static void Ok(bool cond, string what)
    {
        if (!cond) throw new Exception("FAILED: " + what);
        Console.WriteLine("ok  " + what);
    }

    static void Call(object target, string name, params object?[] args)
    {
        var r = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
        (r as Task)?.GetAwaiter().GetResult();
    }

    static string? Claim(string dev, Guid u) => TrialState.Claim(dev, u);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("trialcheck").FullName;
        var paths = Fake.Make<IApplicationPaths>((m, _) => m.ReturnType == typeof(string) ? dir : null);
        var xml = Fake.Make<IXmlSerializer>((m, _) => m.Name == "DeserializeFromFile" ? throw new FileNotFoundException() : null);
        var plugin = new Plugin(paths, xml);
        var cfg = plugin.Configuration;

        // ---- one device per trial, one trial per device, and the admin release (finding 4)
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        Ok(Claim("tv1", a) is null, "A plays first on tv1");
        Ok(Claim("tv1", a) is null, "A again on tv1");
        Ok(Claim("phone", a) == "account", "A on another device is refused");
        Ok(Claim("tv1", b) == "device", "B on A's tv1 is refused");
        Ok(Claim("phone", b) is null, "B on phone (A's refusal claimed nothing)");
        Ok(Claim("phone", a) == "device", "A on B's phone: device rule first");
        Ok(TrialState.Release(a), "release A's lock");
        Ok(!TrialState.Release(a), "release again: it had none");
        Ok(Claim("tablet", a) is null, "A after release: the next device becomes its own");
        Ok(Claim("tv1", a) == "account", "A back on tv1: locked to the tablet now");
        Ok(Claim("tv1", b) == "device", "tv1 keeps its mark: B still refused there");
        TrialState.SaveIfDirty();
        var file = Directory.GetFiles(dir, "trial-usage.json", SearchOption.AllDirectories).Single();
        Ok(File.ReadAllText(file).Contains("\"tablet\"", StringComparison.Ordinal), "the moved lock is saved");

        // ---- stand-ins: sessions and users
        var stops = new List<string>();
        var messages = new List<(string Session, string Header, string Text)>();
        var sessions = new List<SessionInfo>();
        ISessionManager sm = null!;
        sm = Fake.Make<ISessionManager>((m, x) =>
        {
            switch (m.Name)
            {
                case "get_Sessions": return sessions.ToList();
                case "SendPlaystateCommand": stops.Add((string)x[1]!); return null;
                case "SendMessageCommand": var c = (MessageCommand)x[2]!; messages.Add(((string)x[1]!, c.Header, c.Text)); return null;
                default: return null;
            }
        });
        var policies = new Dictionary<Guid, UserPolicy>();
        var updates = new List<(Guid Id, bool Playback)>();
        var um = Fake.Make<IUserManager>((m, x) =>
        {
            switch (m.Name)
            {
                case "GetUserById": var id = (Guid)x[0]!; return policies.ContainsKey(id) ? new User("u", "p", "r") { Id = id } : null;
                case "GetUserDto": var u = (User)x[0]!; var p = policies[u.Id];
                    return new UserDto { Id = u.Id, Policy = new UserPolicy { IsDisabled = p.IsDisabled, EnableMediaPlayback = p.EnableMediaPlayback } };
                case "UpdatePolicyAsync": var uid = (Guid)x[0]!; var np = (UserPolicy)x[1]!;
                    policies[uid] = np; updates.Add((uid, np.EnableMediaPlayback)); return null;
                default: return null;
            }
        });
        var svc = new TrialHostedService(sm, um, NullLogger<TrialHostedService>.Instance);
        var acted = (ConcurrentDictionary<string, DateTime>)typeof(TrialHostedService)
            .GetField("_acted", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;
        SessionInfo Session(string id, Guid user, string device)
            => new(sm, NullLogger.Instance) { Id = id, UserId = user, DeviceId = device, UserName = "t", Client = "Test",
                NowPlayingItem = new BaseItemDto(), PlayState = new PlayerStateInfo(), LastPlaybackCheckIn = DateTime.UtcNow };
        UserExpiry Trial(Guid u, bool trial = true) => new()
            { UserId = u.ToString("N"), Username = "t", ExpiresUtc = DateTime.UtcNow.AddDays(7).ToString("o"), Trial = trial };

        // ---- the end is told once : the server drops an ended account's reports, so its session still looks
        // like it plays; a Stop every tick would cut the end clip
        var c1 = Guid.NewGuid();
        cfg.Expiries = [Trial(c1)];
        policies[c1] = new UserPolicy { EnableMediaPlayback = true };
        TrialState.AddSeconds(c1, cfg.TrialPlaySeconds);
        sessions.Add(Session("s1", c1, "tvc"));
        Call(svc, "Tick");
        Ok(stops.Count(s => s == "s1") == 1 && TrialState.Get(c1).EndedUtc is not null, "hour used: stopped once and ended");
        Ok(updates.SequenceEqual([(c1, false)]), "hour used: playback switched off");
        Ok(messages.Last() == ("s1", cfg.TrialEndHeader, cfg.TrialEndText), "hour used: the end message");
        acted.Clear(); // as if 20 s had passed
        Call(svc, "Tick");
        Call(svc, "Tick");
        Ok(stops.Count(s => s == "s1") == 1, "stale 'playing' session of an ended trial: no second Stop");
        sessions.Clear();

        // ---- a trial paid for while a tick ran is never blocked (finding 2, plugin side)
        var d1 = Guid.NewGuid();
        policies[d1] = new UserPolicy { EnableMediaPlayback = true };
        cfg.Expiries = [Trial(d1, trial: false)];
        Call(svc, "BlockAsync", d1, "d1");
        Ok(policies[d1].EnableMediaPlayback && !updates.Any(u => u.Id == d1), "block skipped: no longer on the trial list");
        cfg.Expiries = [Trial(d1)];
        Call(svc, "BlockAsync", d1, "d1");
        Ok(!policies[d1].EnableMediaPlayback, "block applied while it is a trial");

        // ---- the sync gives playback back to a trial paid after the plugin ended it (finding 2)
        Guid p1 = Guid.NewGuid(), p2 = Guid.NewGuid(), p3 = Guid.NewGuid(), p4 = Guid.NewGuid(), p5 = Guid.NewGuid();
        foreach (var g in new[] { p1, p3, p4, p5 }) TrialState.End(g, "time");
        var was = new HashSet<string>(new[] { p1, p2, p3, p5 }.Select(g => g.ToString("N")));
        var past = Trial(p5, trial: false);
        past.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1).ToString("o");
        var paid = SubscriptionGuardController.Paid(was, [Trial(p1, false), Trial(p2, false), Trial(p3), Trial(p4, false), past], DateTime.UtcNow)
            .Select(x => Guid.Parse(x.UserId)).ToList();
        Ok(paid.SequenceEqual([p1]), "paid: was a trial, ended here, now paid and running (not: unended, still trial, never trial, term over)");
        var ctl = new SubscriptionGuardController(null!, um, NullLogger<SubscriptionGuardController>.Instance);
        policies[p1] = new UserPolicy { EnableMediaPlayback = false };
        policies[p2] = new UserPolicy { EnableMediaPlayback = false, IsDisabled = true };
        Call(ctl, "UnblockAsync", Trial(p1, false));
        Call(ctl, "UnblockAsync", Trial(p2, false));
        Ok(policies[p1].EnableMediaPlayback, "unblock: playback back on");
        Ok(!policies[p2].EnableMediaPlayback && !updates.Any(u => u.Id == p2), "unblock: a disabled account is left alone");

        // ---- a device refusal is not an end (finding 3): the notice header, never "time is over"
        Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid();
        cfg.Expiries = [Trial(e1), Trial(e2)];
        Ok(Claim("tve", e1) is null, "E1 owns tve");
        var other = Session("s2", e1, "phonee");
        sessions.Add(other);
        Call(svc, "HandleStartAsync", new PlaybackProgressEventArgs { Session = other });
        Ok(stops.Last() == "s2" && messages.Last() == ("s2", cfg.TrialNoticeHeader, cfg.TrialOtherDeviceText),
            "E1 on another device: Stop + notice header + 'first device only'");
        var shared = Session("s3", e2, "tve");
        sessions.Add(shared);
        Call(svc, "HandleStartAsync", new PlaybackProgressEventArgs { Session = shared });
        Ok(stops.Last() == "s3" && messages.Last() == ("s3", cfg.TrialNoticeHeader, cfg.TrialDeviceText),
            "E2 on E1's device: Stop + notice header + 'device had a trial'");

        // ---- the advert for trial accounts: every title, every app, never charged to the hour
        var ps = typeof(Plugin).Assembly.GetType("Jellyfin.Plugin.SubscriptionGuard.Enforcement.PrerollState")!;   // internal
        string Kind(string user) => ps.GetMethod("Select")!.Invoke(null, [user])!.ToString()!;
        (string, int, int) ClipFor(string kind)
            => ((string, int, int))ps.GetMethod("ClipFor")!.Invoke(null, [Enum.Parse(ps.GetNestedType("ClipKind")!, kind)])!;
        var t1 = Guid.NewGuid();
        cfg.Expiries = [new UserExpiry { UserId = t1.ToString("N"), Username = "adtrial",
            ExpiresUtc = DateTime.UtcNow.AddDays(7).ToString("o"), Trial = true }];
        cfg.AdPrerollPath = "/x/plans-ad.mp4";
        cfg.AdPrerollEnabled = false;                  // paying customers: no advert
        cfg.TrialAdEnabled = false;
        Ok(Kind("adtrial") == "None", "trial ad off: nothing");
        cfg.TrialAdEnabled = true;
        Ok(Kind("adtrial") == "TrialAd", "trial ad on: the trial gets it");
        Ok(ClipFor("TrialAd") == ("/x/plans-ad.mp4", cfg.AdPrerollClipSeconds, 0),
            "trial ad: the advert's clip, no cooldown (every title)");
        Ok(Kind("someone-paying") is not ("Ad" or "TrialAd"),
            "paying customer: still no advert");
        sessions.Clear();
        var ads = Session("sa", t1, "tva");
        ads.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Video { Path = "/x/plans-ad.mp4" };
        sessions.Add(ads);
        var before = TrialState.Get(t1).UsedSeconds;
        Call(svc, "Tick");
        ads.LastPlaybackCheckIn = DateTime.UtcNow;
        var clock = (ConcurrentDictionary<string, DateTime>)typeof(TrialHostedService)
            .GetField("_last", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(svc)!;
        clock["sa"] = DateTime.UtcNow.AddSeconds(-20);  // as if 20 s of the advert had played since the last step
        Call(svc, "Tick");
        Ok(TrialState.Get(t1).UsedSeconds == before, "advert playing: no seconds charged");
        ads.FullNowPlayingItem = new MediaBrowser.Controller.Entities.Video { Path = "/media/film.mkv" };
        Call(svc, "Tick");
        Ok(TrialState.Get(t1).UsedSeconds == before, "first step of the film after the advert: nothing of the advert");
        clock["sa"] = DateTime.UtcNow.AddSeconds(-10);
        Call(svc, "Tick");
        Ok(TrialState.Get(t1).UsedSeconds >= before + 9, "the film: counted");
        policies[t1] = new UserPolicy { EnableMediaPlayback = true };
        TrialState.AddSeconds(t1, cfg.TrialPlaySeconds);
        Call(svc, "Tick");
        Ok(Kind("adtrial") == "None", "trial over: no more advert (the end clip takes over)");
        sessions.Clear();

        Directory.Delete(dir, true);
        Console.WriteLine("trial check ok");
    }
}
