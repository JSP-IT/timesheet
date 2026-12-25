using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Timesheet.Data;
using Timesheet.Domain;

namespace Timesheet.Auth;

public enum LoginOutcome
{
    Success,
    Invalid,
    Locked,
}

/// <summary>Passwords, sign-in with lockout, and the claims of the sign-in cookie.</summary>
public sealed class AccountService(IDbContextFactory<TimesheetDbContext> dbFactory, TimeProvider time)
{
    public const int MinPasswordLength = 10;
    public const int MaxPasswordLength = 200;
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    public const string StampClaim = "ts:stamp";
    public const string LocaleClaim = "ts:locale";

    private static readonly PasswordHasher<User> Hasher = new();

    // Verifying against a fixed hash for unknown emails takes as long as for real accounts.
    private static readonly string DummyHash = Hasher.HashPassword(new User { Name = "", Email = "" }, "not-a-real-password");

    public static bool IsValidPassword(string? password) =>
        password is not null && password.Length is >= MinPasswordLength and <= MaxPasswordLength;

    public static string HashPassword(User user, string password)
    {
        if (!IsValidPassword(password))
        {
            throw new ArgumentException("The password does not meet the requirements.", nameof(password));
        }
        return Hasher.HashPassword(user, password);
    }

    public static void SetPassword(User user, string password)
    {
        user.PasswordHash = HashPassword(user, password);
        user.SecurityStamp = NewToken();
        user.FailedLogins = 0;
        user.LockedUntilUtc = null;
    }

    public async Task<(LoginOutcome Outcome, User? User)> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var normalized = NormalizeEmail(email);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == normalized, ct);

        if (user is null || !user.IsActive || !user.HasPassword)
        {
            Hasher.VerifyHashedPassword(new User { Name = "", Email = "" }, DummyHash, password);
            return (LoginOutcome.Invalid, null);
        }
        if (user.LockedUntilUtc > now)
        {
            return (LoginOutcome.Locked, null);
        }

        var result = Hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (result == PasswordVerificationResult.Failed)
        {
            user.FailedLogins++;
            if (user.FailedLogins >= MaxFailedLogins)
            {
                user.FailedLogins = 0;
                user.LockedUntilUtc = now + LockoutDuration;
            }
            await db.SaveChangesAsync(ct);
            return (LoginOutcome.Invalid, null);
        }

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = Hasher.HashPassword(user, password);
        }
        user.FailedLogins = 0;
        user.LockedUntilUtc = null;
        user.LastLoginUtc = now;
        await db.SaveChangesAsync(ct);
        return (LoginOutcome.Success, user);
    }

    public static ClaimsPrincipal Principal(User user)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, user.Name),
                new Claim(ClaimTypes.Role, user.Role.ToString()),
                new Claim(StampClaim, user.SecurityStamp),
                new Claim(LocaleClaim, user.Locale),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    /// <summary>The current account, or null if it no longer exists, is inactive or its sessions were ended.</summary>
    public async Task<User?> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        if (!int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            return null;
        }
        var stamp = principal.FindFirstValue(StampClaim);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
        return user is { IsActive: true } && user.SecurityStamp == stamp ? user : null;
    }

    public async Task<User?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
    }

    public async Task<bool> AnyUsersAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Users.AnyAsync(ct);
    }

    /// <summary>Creates the first administrator. Returns null if an account already exists.</summary>
    public async Task<User?> CreateFirstAdminAsync(string name, string email, string password, string locale, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Users.AnyAsync(ct))
        {
            return null;
        }
        var user = new User
        {
            Name = name.Trim(),
            Email = NormalizeEmail(email),
            Role = UserRole.Admin,
            Locale = Localization.Text.Normalize(locale),
            LastLoginUtc = time.GetUtcNow().UtcDateTime,
        };
        SetPassword(user, password);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return user;
    }

    /// <summary>Changes the password if the current one is right. Ends the user's other sessions.</summary>
    public async Task<User?> ChangePasswordAsync(int userId, string current, string next, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
        if (user is null || !user.HasPassword || Hasher.VerifyHashedPassword(user, user.PasswordHash, current) == PasswordVerificationResult.Failed)
        {
            return null;
        }
        SetPassword(user, next);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    /// <summary>A random URL-safe token with 256 bits of entropy.</summary>
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
