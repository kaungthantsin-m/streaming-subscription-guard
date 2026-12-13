using System;
using System.Collections.Concurrent;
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
/// B4: the PORTAL blocks streaming for expired accounts server-side (zero leak, every client),
/// keeping them login-able so this service can push a branded in-client renew message when a
/// client's command channel connects. For expired users on a client that CAN'T render a message
/// (Swiftfin/Streamyfin/… — matched by name, the reliable signal), it instead hard-disables the
/// account (the grace/message is pointless there). It only ever DISABLES — re-enable on renewal is
/// the portal's job — so it can never undo an admin's ban.
/// </summary>
public sealed class EnforcementHostedService : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly IUserManager _userManager;
    private readonly ILogger<EnforcementHostedService> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _lastAction = new();

    public EnforcementHostedService(ISessionManager sessions, IUserManager userManager, ILogger<EnforcementHostedService> logger)
    {
        _sessions = sessions;
        _userManager = userManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.SessionControllerConnected += OnSession;
        _sessions.SessionActivity += OnSession;
        _logger.LogInformation("SubscriptionGuard messaging active (SessionControllerConnected + SessionActivity).");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.SessionControllerConnected -= OnSession;
        _sessions.SessionActivity -= OnSession;
        return Task.CompletedTask;
    }

    private void OnSession(object? sender, SessionEventArgs e)
    {
        _ = Task.Run(() => HandleAsync(e?.SessionInfo));
    }

    private async Task HandleAsync(SessionInfo? session)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null || !cfg.Enabled || session is null || string.IsNullOrEmpty(session.Id))
            {
                return;
            }

            var userId = session.UserId;
            if (userId == Guid.Empty)
            {
                return;
            }

            var rec = cfg.Expiries.FirstOrDefault(
                x => Guid.TryParse(x.UserId, out var g) && g == userId);
            if (rec is null || string.IsNullOrWhiteSpace(rec.ExpiresUtc))
            {
                return; // unknown user → do nothing (fail-safe)
            }

            if (rec.Trial)
            {
                return; // a free-trial account: TrialHostedService meters it, no renewal messages
            }

            if (!DateTime.TryParse(
                    rec.ExpiresUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var expiry))
            {
                return;
            }

            var now = DateTime.UtcNow;
            var noMessage = IsNoMessageClient(session.Client, cfg);

            string header, text, kind;
            TimeSpan throttle;

            if (now >= expiry)
            {
                // Expired. If the client can't show a message, hard-disable instead of soft-block.
                if (noMessage)
                {
                    if (cfg.HardBlockNoMessageClients)
                    {
                        await HardDisableAsync(userId, session).ConfigureAwait(false);
                    }

                    return;
                }

                header = cfg.ExpiredHeader;
                text = cfg.ExpiredText;
                throttle = TimeSpan.FromHours(4);
                kind = "expired";
            }
            else if (cfg.WarnDays > 0 && now >= expiry.AddDays(-cfg.WarnDays))
            {
                // Near expiry but still ACTIVE (paying) — only nudge; never disable. Can't message
                // this client → skip silently.
                if (noMessage)
                {
                    return;
                }

                var days = Math.Max(1, (int)Math.Ceiling((expiry - now).TotalDays));
                header = cfg.WarnHeader;
                text = cfg.WarnText.Replace("{days}", days.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                throttle = TimeSpan.FromHours(20);
                kind = "warn";
            }
            else
            {
                return; // active, not near expiry
            }

            if (!ShouldAct(userId, kind, throttle))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            await _sessions.SendMessageCommand(
                string.Empty,
                session.Id,
                new MessageCommand { Header = header, Text = text, TimeoutMs = cfg.MessageTimeoutMs },
                CancellationToken.None).ConfigureAwait(false);

            _logger.LogInformation("SubscriptionGuard: {Kind} message → user={User} client={Client}", kind, session.UserName, session.Client);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard session-handling error");
        }
    }

    private async Task HardDisableAsync(Guid userId, SessionInfo session)
    {
        // Throttle the attempt (session events are frequent); once disabled the user can't create
        // new sessions anyway.
        if (!ShouldAct(userId, "harddisable", TimeSpan.FromHours(6)))
        {
            return;
        }

        try
        {
            var user = _userManager.GetUserById(userId);
            if (user is null)
            {
                return;
            }

            var dto = _userManager.GetUserDto(user, string.Empty);
            if (dto?.Policy is null || dto.Policy.IsDisabled)
            {
                return; // already disabled (by us earlier, the portal, or an admin) — leave it
            }

            dto.Policy.IsDisabled = true;
            await _userManager.UpdatePolicyAsync(userId, dto.Policy).ConfigureAwait(false);
            _logger.LogInformation(
                "SubscriptionGuard: hard-disabled expired user {User} on no-message client {Client}",
                session.UserName, session.Client);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard hard-disable error");
        }
    }

    /// <summary>True if the client cannot render a DisplayMessage (matched by name — the stable
    /// signal; the SupportsRemoteControl / SupportedCommands flags are transient and unreliable).</summary>
    private static bool IsNoMessageClient(string? client, PluginConfiguration cfg)
    {
        if (string.IsNullOrEmpty(client))
        {
            return false; // unknown → treat as message-capable so we never hard-block on uncertainty
        }

        return cfg.NoMessageClients.Any(
            n => !string.IsNullOrWhiteSpace(n) && client.Contains(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Per user+kind throttle, atomic compare-and-swap so concurrent events can't double-act.</summary>
    private bool ShouldAct(Guid userId, string kind, TimeSpan window)
    {
        var key = userId.ToString("N") + ":" + kind;
        var now = DateTime.UtcNow;
        while (true)
        {
            if (_lastAction.TryGetValue(key, out var last))
            {
                if (now - last < window)
                {
                    return false;
                }

                if (_lastAction.TryUpdate(key, now, last))
                {
                    return true;
                }
            }
            else if (_lastAction.TryAdd(key, now))
            {
                return true;
            }
        }
    }
}
