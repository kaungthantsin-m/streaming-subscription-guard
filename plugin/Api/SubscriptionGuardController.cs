using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.SubscriptionGuard.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubscriptionGuard.Api;

/// <summary>Admin API used by the portal sync job to push per-user subscription expiries.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("SubscriptionGuard")]
[Produces("application/json")]
public class SubscriptionGuardController : ControllerBase
{
    private readonly IDbContextFactory<JellyfinDbContext> _dbFactory;
    private readonly IUserManager _users;
    private readonly ILogger<SubscriptionGuardController> _logger;

    public SubscriptionGuardController(IDbContextFactory<JellyfinDbContext> dbFactory, IUserManager users, ILogger<SubscriptionGuardController> logger)
    {
        _dbFactory = dbFactory;
        _users = users;
        _logger = logger;
    }

    /// <summary>Replaces the full expiry map. Body: [{ "username": "...", "expiresUtc": "2026-10-16T00:00:00Z" }].</summary>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SyncResult>> Sync([FromBody] ExpiryInput[] items)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        items ??= Array.Empty<ExpiryInput>();

        // ONE narrow query (Id, Username) for all users instead of a full user-graph load per item
        // (IUserManager.GetUserByName, ~665 per sync). Keyed exactly like GetUserByName matches
        // (NormalizedUsername == name.ToUpperInvariant()), so matched/unknown counts are unchanged.
        // Rebuilt every call, never cached: a deleted and re-created username must map to its new Id.
        var users = new Dictionary<string, (Guid Id, string Username)>(StringComparer.Ordinal);
        using (var db = _dbFactory.CreateDbContext())
        {
            foreach (var u in db.Users.Select(u => new { u.NormalizedUsername, u.Id, u.Username }))
            {
                users.TryAdd(u.NormalizedUsername, (u.Id, u.Username));
            }
        }

        var map = new List<UserExpiry>();
        int matched = 0, unknown = 0, invalid = 0;

        foreach (var it in items)
        {
            if (string.IsNullOrWhiteSpace(it.Username))
            {
                continue;
            }

            // Reject unparseable dates here rather than silently failing open downstream.
            if (!DateTime.TryParse(
                    it.ExpiresUtc,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out _))
            {
                invalid++;
                continue;
            }

            if (!users.TryGetValue(it.Username.ToUpperInvariant(), out var user))
            {
                unknown++;
                continue;
            }

            map.Add(new UserExpiry
            {
                UserId = user.Id.ToString("N"),
                Username = user.Username,
                ExpiresUtc = it.ExpiresUtc!,
                Trial = it.Trial == true
            });
            matched++;
        }

        // Anti-wipe guard on the RESULT (not the input length): a zero-yield sync — all items
        // invalid / unknown / empty-username — must never overwrite a healthy map, or every user
        // becomes "unknown" and enforcement silently switches OFF (unknown = fail-safe allow).
        if (map.Count == 0 && plugin.Configuration.Expiries.Count > 0)
        {
            _logger.LogWarning(
                "SubscriptionGuard: refusing zero-match sync (received {Received}, unknown {Unknown}, invalid {Invalid}) against a non-empty map ({Count} users)",
                items.Length, unknown, invalid, plugin.Configuration.Expiries.Count);
            return BadRequest("Refusing to overwrite a non-empty expiry map with a zero-match sync.");
        }

        var wasTrial = plugin.Configuration.Expiries.Where(x => x.Trial).Select(x => x.UserId).ToHashSet(StringComparer.Ordinal);
        plugin.Configuration.Expiries = map;
        plugin.SaveConfiguration();
        _logger.LogInformation("SubscriptionGuard: expiry sync — matched {Matched}, unknown {Unknown}, invalid {Invalid}", matched, unknown, invalid);

        foreach (var x in Paid(wasTrial, map, DateTime.UtcNow))
        {
            await UnblockAsync(x).ConfigureAwait(false);
        }

        return new SyncResult { Matched = matched, Unknown = unknown, Invalid = invalid, Received = items.Length };
    }

    /// <summary>Trials paid for that this plugin had ended: on the trial list before this sync, off it now, their trial
    /// over (TrialState) and their paid term running. The portal turns playback on when it credits a payment, but a sync
    /// that did not reach the plugin left the account on the trial list, and the plugin could end the trial after that
    /// and switch playback off on a paid account; nothing else would switch it back on. Only at this change, once: a
    /// later switch-off by the portal is its own.</summary>
    public static IEnumerable<UserExpiry> Paid(ISet<string> wasTrial, IEnumerable<UserExpiry> map, DateTime now)
        => map.Where(x => !x.Trial && wasTrial.Contains(x.UserId)
            && Guid.TryParse(x.UserId, out var g) && Enforcement.TrialState.Get(g).EndedUtc is not null
            && DateTime.TryParse(x.ExpiresUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var exp) && exp > now);

    // Undoes only the trial's own block (TrialHostedService.BlockAsync): playback, never a disabled account.
    private async Task UnblockAsync(UserExpiry x)
    {
        try
        {
            var user = _users.GetUserById(Guid.Parse(x.UserId));
            var dto = user is null ? null : _users.GetUserDto(user, string.Empty);
            if (dto?.Policy is null || dto.Policy.IsDisabled || dto.Policy.EnableMediaPlayback)
            {
                return;
            }

            dto.Policy.EnableMediaPlayback = true;
            await _users.UpdatePolicyAsync(user!.Id, dto.Policy).ConfigureAwait(false);
            _logger.LogWarning("SubscriptionGuard trial: {User} paid after its trial ended: playback switched back on", x.Username);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SubscriptionGuard trial: could not switch playback back on for {User}", x.Username);
        }
    }

    /// <summary>Frees a trial account's device lock (see TrialState.Release): for a customer whose app got a new
    /// DeviceId (reinstall, cleared data, another browser), or staff who played on it. 404 = not a trial account.</summary>
    [HttpDelete("Trials/{username}/Device")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult ReleaseTrialDevice([FromRoute] string username)
    {
        var rec = Plugin.Instance?.Configuration.Expiries.FirstOrDefault(
            x => x.Trial && string.Equals(x.Username, username, StringComparison.OrdinalIgnoreCase));
        if (rec is null || !Guid.TryParse(rec.UserId, out var g))
        {
            return NotFound();
        }

        var freed = Enforcement.TrialState.Release(g);
        Enforcement.TrialState.SaveIfDirty();
        _logger.LogWarning("SubscriptionGuard trial: device lock of {User} freed by an administrator ({Had})", rec.Username,
            freed ? "it had one" : "it had none");
        return NoContent();
    }

    /// <summary>The trial accounts and how much of their time they used: the bot asks this to follow up
    /// a customer whose free hour is over (EndedUtc set).</summary>
    [HttpGet("Trials")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<TrialInfo[]> Trials()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return cfg.Expiries.Where(x => x.Trial).Select(x =>
        {
            var u = Guid.TryParse(x.UserId, out var g) ? Enforcement.TrialState.Get(g) : default;
            return new TrialInfo
            {
                Username = x.Username,
                UsedSeconds = u.UsedSeconds,
                LimitSeconds = cfg.TrialPlaySeconds,
                EndedUtc = u.EndedUtc is DateTime e ? e.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) : string.Empty,
                EndedBy = u.EndedBy ?? string.Empty
            };
        }).ToArray();
    }

    /// <summary>Quick health/status view.</summary>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatusResult> Status()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var now = DateTime.UtcNow;
        var expired = cfg.Expiries.Count(x =>
            DateTime.TryParse(x.ExpiresUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var d) && now >= d);

        return new StatusResult
        {
            Enabled = cfg.Enabled,
            TrackedUsers = cfg.Expiries.Count,
            ExpiredUsers = expired
        };
    }
}

public class ExpiryInput
{
    public string? Username { get; set; }

    public string? ExpiresUtc { get; set; }

    /// <summary>A free-trial account: ExpiresUtc is then the end of its window (the window the portal sends (7 days)).</summary>
    public bool? Trial { get; set; }
}

public class TrialInfo
{
    public string Username { get; set; } = string.Empty;

    public int UsedSeconds { get; set; }

    public int LimitSeconds { get; set; }

    /// <summary>When the trial ended (time used up or its window passed), ISO UTC; empty while it runs.</summary>
    public string EndedUtc { get; set; } = string.Empty;

    public string EndedBy { get; set; } = string.Empty;
}

public class SyncResult
{
    public int Matched { get; set; }

    public int Unknown { get; set; }

    public int Invalid { get; set; }

    public int Received { get; set; }
}

public class StatusResult
{
    public bool Enabled { get; set; }

    public int TrackedUsers { get; set; }

    public int ExpiredUsers { get; set; }
}
