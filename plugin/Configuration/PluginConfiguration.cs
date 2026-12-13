using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubscriptionGuard.Configuration;

/// <summary>One user's subscription expiry, keyed by Jellyfin user id.</summary>
public class UserExpiry
{
    /// <summary>Jellyfin user id (Guid "N"/"D" string).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Username, kept only for readability/debugging in the config XML.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Subscription end, ISO-8601 UTC. Empty = no known expiry (never enforced).</summary>
    public string ExpiresUtc { get; set; } = string.Empty;

    /// <summary>A free-trial account (2026-11-22): metered by TrialHostedService instead of the
    /// renewal messages; ExpiresUtc is then the end of its trial window (the window the portal sends (7 days)).</summary>
    public bool Trial { get; set; }
}

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Master switch. When false the plugin sends no messages.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Play a short reminder clip before playback for users whose subscription is
    /// nearly up. Off means no user ever sees a pre-roll.</summary>
    public bool PrerollEnabled { get; set; } = true;

    /// <summary>Show the pre-roll when the subscription ends within this many days.
    /// Users outside the window — and users with no known expiry — get nothing.</summary>
    public int PrerollDays { get; set; } = 7;

    /// <summary>Full path to the pre-roll video on the server. Must be readable by Jellyfin.</summary>
    public string PrerollPath { get; set; } = "/srv/media/prerolls/renew-reminder.mp4";

    /// <summary>Don't repeat the pre-roll more often than this per user (minutes).
    /// 0 = show on every playback.</summary>
    public int PrerollCooldownMinutes { get; set; } = 0;

    /// <summary>Play the clip for EVERY customer, not only those near expiry.
    /// The clip stopped being an expiry warning on 2026-08-07 and became the
    /// notice pointing customers at the new Page, which everyone needs to see —
    /// the old Page is restricted and the new one had 6 followers.
    /// When true, PrerollDays is ignored.</summary>
    public bool PrerollAllUsers { get; set; } = true;

    /// <summary>Clients that ignore the play command get an on-screen message
    /// instead. That popup is far more intrusive than an 8-second clip, so it
    /// keeps its own throttle even when the clip plays on every video.</summary>
    public int PrerollFallbackCooldownMinutes { get; set; } = 720;

    /// <summary>Header of the on-screen notice used when a client won't play the clip.</summary>
    public string PrerollMessageHeader { get; set; } = "📢 Example Store";

    /// <summary>Body of that notice. Points at the NEW Page — the old one is
    /// restricted, so the address customers already have no longer reaches us.</summary>
    public string PrerollMessageText { get; set; } =
        "ဆက်သွယ်ရန် / သက်တမ်းတိုးရန် — Messenger တွင် \"Example Store\" (Page အသစ်) ကို ရှာပါ။ "
        + "m.me/example";

    /// <summary>Clip length in seconds, used to time the resume. 0 = trust the
    /// library item's RunTimeTicks.
    ///
    /// Needed because the clip lives OUTSIDE any library (deliberately — see
    /// PrerollItemId), so Jellyfin will not re-probe it: swapping in a longer
    /// file leaves the item reporting the old duration and the resume fires
    /// early, cutting the clip off. Replacing an 8s clip with a 12s one on
    /// 2026-08-08 hit exactly that.</summary>
    public int PrerollClipSeconds { get; set; } = 0;

    /// <summary>Library id of the clip, written by the plugin. The clip is registered as an
    /// item with NO parent folder, so it is playable by id yet absent from browsing and
    /// search — those run ancestor-filtered queries, direct playback does not. Scanning it in
    /// as an ordinary library file made it public: a customer searching "renew" got
    /// "renew-reminder" back, and the folder was showing under Recordings.
    /// Empty = resolve/create on next use.</summary>
    public Guid PrerollItemId { get; set; }

    // --- ad preroll -------------------------------------------------------
    // A SECOND clip, for everyone the renewal notice does not apply to. The
    // renewal window always wins: a customer 3 days from expiry must get the
    // renewal clip, never the advert.
    public bool AdPrerollEnabled { get; set; }

    public string AdPrerollPath { get; set; } = string.Empty;

    /// <summary>Deliberately much longer than the renewal cooldown. The renewal
    /// notice is urgent and time-boxed; an advert in front of every episode is
    /// how you make a paying customer resent the service.</summary>
    public int AdPrerollCooldownMinutes { get; set; } = 2880;

    public int AdPrerollClipSeconds { get; set; } = 20;

    public Guid AdPrerollItemId { get; set; } = Guid.Empty;

    /// <summary>The advert plays only on these apps: comma-separated, matched as a case-insensitive substring of the
    /// session's client name. Android TV and Android phones only. Empty = every app.
    /// A STRING on purpose: List&lt;string&gt; settings in this file are appended to on every load (NoMessageClients
    /// has grown to ~700 entries), a string is replaced.</summary>
    public string AdPrerollClients { get; set; } = "Android,ExampleApp,Dune,Findroid,Streamyfin";

    /// <summary>...but never on a device whose name contains one of these (Streamyfin also runs on iPhone / iPad).</summary>
    public string AdPrerollExcludeDevices { get; set; } = "iPhone,iPad,iOS,Mac";

    /// <summary>Show a "renew soon" nudge starting this many days before expiry (0 = off).</summary>
    public int WarnDays { get; set; } = 3;

    /// <summary>How long the on-screen message stays up (milliseconds).</summary>
    public long MessageTimeoutMs { get; set; } = 15000;

    /// <summary>Hard-disable an expired account the moment it's seen on a client that can't render
    /// the in-client message — the soft-block grace is pointless for those. Keyed on client NAME
    /// (below), not the transient SupportsRemoteControl flag, so it never misfires on a Jellyfin
    /// app whose control channel is briefly down. NOTE: Jellyfin policy is per-account, so this
    /// disables the whole account across all its devices.</summary>
    public bool HardBlockNoMessageClients { get; set; } = true;

    /// <summary>Client names (substring, case-insensitive) that cannot receive a DisplayMessage.
    /// An expired user seen on one of these is hard-disabled instead of left in soft-block.</summary>
    public List<string> NoMessageClients { get; set; } = new()
    {
        "Swiftfin", "Streamyfin", "Infuse", "AFinity", "Findroid"
    };

    /// <summary>Header of the block message shown when an expired user tries to play.</summary>
    public string ExpiredHeader { get; set; } = "⏰ သက်တမ်းကုန်ပါပြီ";

    /// <summary>Body of the block message. Renew CTA.</summary>
    public string ExpiredText { get; set; } =
        "သင့် Subscription သက်တမ်းကုန်သွားပါပြီ။ "
        + "Example Store မှာ သက်တမ်းတိုးပါ။";

    /// <summary>Header of the near-expiry warning nudge.</summary>
    public string WarnHeader { get; set; } = "⏳ သက်တမ်း နီးပါပြီ";

    /// <summary>Body of the warning nudge. "{days}" is replaced with the days remaining.</summary>
    public string WarnText { get; set; } =
        "သင့် Subscription နောက်ထပ် {days} ရက်ကျန်ပါတယ်။ "
        + "Example Store မှာ ကြိုတင် သက်တမ်းတိုးထားပါ။";

    /// <summary>Free trial: a trial account may WATCH this many seconds (counted only
    /// while a video plays), on one screen, once per device; then playback stops and is blocked until
    /// it is paid for. 0 = trials are not metered.</summary>
    public bool TrialEnabled { get; set; } = true;

    /// <summary>Trial accounts get the advert (AdPrerollPath) before EVERY title, on every app, whatever
    /// AdPrerollEnabled / AdPrerollClients / the cooldown say; its seconds are never charged to the trial's hour.</summary>
    public bool TrialAdEnabled { get; set; }

    public int TrialPlaySeconds { get; set; } = 3600;

    /// <summary>Shown when a trial account starts a video. "{minutes}" = whole minutes left.</summary>
    public string TrialNoticeHeader { get; set; } = "🎁 အခမဲ့ စမ်းကြည့်ချိန်";

    public string TrialNoticeText { get; set; } =
        "{minutes} မိနစ် ကျန်ပါသေးတယ်။ ဆက်ကြည့်ချင်ရင် Messenger မှာ ဝယ်ယူနိုင်ပါတယ်။";

    /// <summary>Shown when the trial time (or its window, the one the portal sends (7 days)) is used up.</summary>
    public string TrialEndHeader { get; set; } = "⏰ အခမဲ့ စမ်းကြည့်ချိန် ကုန်ပါပြီ";

    public string TrialEndText { get; set; } =
        "Messenger မှာ Plan ရွေးပြီး ဆက်ကြည့်နိုင်ပါတယ်။";

    /// <summary>Shown when the device already had another trial account.</summary>
    public string TrialDeviceText { get; set; } =
        "ဒီ Device မှာ အခမဲ့ စမ်းကြည့်ပြီးသားပါ။ Messenger မှာ ဝယ်ယူပြီး ကြည့်နိုင်ပါတယ်။";

    /// <summary>Shown when a trial account plays on another device than the first one it played on.</summary>
    public string TrialOtherDeviceText { get; set; } =
        "အခမဲ့ စမ်းကြည့်ခြင်းကို ပထမဆုံး ကြည့်ခဲ့တဲ့ Device တစ်ခုတည်းမှာသာ ကြည့်နိုင်ပါတယ်။";

    /// <summary>Shown when a trial account starts a second video while one already plays.</summary>
    public string TrialOneScreenText { get; set; } =
        "အခမဲ့ စမ်းကြည့်ချိန်မှာ Screen တစ်ခုတည်းနဲ့သာ ကြည့်နိုင်ပါတယ်။";

    /// <summary>Per-user expiry map, synced from the portal.</summary>
    public List<UserExpiry> Expiries { get; set; } = new();
}
