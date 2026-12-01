using System.Security.Cryptography;
using System.Text;
using MediCare.Data.Entities;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MediCare.Services.Otp;

public class OtpService : IOtpService
{
    private readonly IUnitOfWork _uow;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly INotificationService _notificationService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<OtpService> _logger;

    private const int CodeValidityMinutes = 10;
    private const int MaxFailedAttempts = 5;
    private const int DefaultCooldownSeconds = 60;
    private const string FallbackHashKey = "MediCare_Default_Hmac_Secret_Key_For_Development_Only";

    public OtpService(
        IUnitOfWork uow,
        UserManager<ApplicationUser> userManager,
        INotificationService notificationService,
        IConfiguration configuration,
        ILogger<OtpService> logger)
    {
        _uow = uow;
        _userManager = userManager;
        _notificationService = notificationService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<OtpSendResult> SendOtpByEmailAsync(string email)
    {
        var user = await _userManager.FindByEmailAsync(email);
        if (user is null)
            return OtpSendResult.UserNotFound();

        return await SendOtpAsync(user.Id);
    }

    public async Task<OtpSendResult> SendOtpAsync(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
            return OtpSendResult.UserNotFound();

        if (user.IsEmailVerified)
            return OtpSendResult.AlreadyVerified();

        var recipientName = string.IsNullOrWhiteSpace(user.FullName) ? user.Email! : user.FullName;
        return await IssueOtpCoreAsync(user, plainCode =>
            _notificationService.SendOtpEmailAsync(userId, user.Email!, recipientName, plainCode));
    }

    public async Task<OtpSendResult> SendPasswordChangeOtpAsync(string userId)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null || user.IsDeleted || user.IsSuspended)
            return OtpSendResult.UserNotFound();

        var recipientName = string.IsNullOrWhiteSpace(user.FullName) ? user.Email! : user.FullName;
        return await IssueOtpCoreAsync(user, plainCode =>
            _notificationService.SendPasswordChangeOtpEmailAsync(userId, user.Email!, recipientName, plainCode));
    }

    public async Task<OtpCooldownInfo> GetLatestOtpInfoAsync(string userId)
    {
        var latestCode = await _uow.OtpCodes.GetLatestForUserAsync(userId);
        if (latestCode is null)
            return new OtpCooldownInfo(false, 0);

        var remaining = GetRemainingCooldownSeconds(latestCode);
        var hasActive = !latestCode.IsUsed
            && latestCode.ExpiresAt > DateTime.UtcNow
            && latestCode.FailedAttempts < MaxFailedAttempts;

        return new OtpCooldownInfo(hasActive, remaining);
    }

    public async Task<OtpVerifyResult> VerifyOtpByEmailAsync(string email, string plainCode)
    {
        var user = await _userManager.FindByEmailAsync(email);
        if (user is null)
            return OtpVerifyResult.UserNotFound();

        return await VerifyOtpAsync(user.Id, plainCode);
    }

    public async Task<OtpVerifyResult> VerifyOtpAsync(string userId, string plainCode)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
            return OtpVerifyResult.UserNotFound();

        if (user.IsEmailVerified)
            return OtpVerifyResult.AlreadyVerified();

        return await VerifyOtpCoreAsync(user, plainCode, missingCodeIsExpired: false, async () =>
        {
            user.IsEmailVerified = true;
            user.EmailConfirmed = true;
            await _userManager.UpdateAsync(user);
            _logger.LogInformation("User {UserId} successfully verified email OTP", user.Id);
        });
    }

    public async Task<OtpVerifyResult> VerifyPasswordChangeOtpAsync(string userId, string plainCode)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null || user.IsDeleted || user.IsSuspended)
            return OtpVerifyResult.UserNotFound();

        return await VerifyOtpCoreAsync(user, plainCode, missingCodeIsExpired: true, () =>
        {
            _logger.LogInformation("User {UserId} successfully verified password-change OTP", user.Id);
            return Task.CompletedTask;
        });
    }

    private async Task<OtpSendResult> IssueOtpCoreAsync(ApplicationUser user, Func<string, Task> sendEmailAsync)
    {
        var latestCode = await _uow.OtpCodes.GetLatestForUserAsync(user.Id);
        if (latestCode is not null)
        {
            var remaining = GetRemainingCooldownSeconds(latestCode);
            if (remaining > 0)
                return OtpSendResult.CooldownActive(remaining);
        }

        // Invalidate all older unused codes for this user
        await _uow.OtpCodes.InvalidateAllForUserAsync(user.Id);

        // Generate cryptographically secure 6-digit code (including leading zeros)
        var plainCode = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
        var codeHash = ComputeHash(plainCode);

        var otp = new OtpCode
        {
            UserId = user.Id,
            CodeHash = codeHash,
            ExpiresAt = DateTime.UtcNow.AddMinutes(CodeValidityMinutes),
            FailedAttempts = 0,
            IsUsed = false,
            CreatedAt = DateTime.UtcNow
        };

        await _uow.OtpCodes.AddAsync(otp);
        await _uow.SaveChangesAsync();

        // Send OTP email (never logs plain code except development console sender)
        await sendEmailAsync(plainCode);

        _logger.LogInformation("Issued new OTP for user {UserId}", user.Id);
        return OtpSendResult.Success();
    }

    private async Task<OtpVerifyResult> VerifyOtpCoreAsync(
        ApplicationUser user,
        string plainCode,
        bool missingCodeIsExpired,
        Func<Task> onVerifiedAsync)
    {
        var latestCode = await _uow.OtpCodes.GetLatestForUserAsync(user.Id);
        if (latestCode is null)
            return missingCodeIsExpired ? OtpVerifyResult.Expired() : OtpVerifyResult.WrongCode(0);

        if (latestCode.IsUsed)
            return OtpVerifyResult.Expired();

        if (latestCode.FailedAttempts >= MaxFailedAttempts)
            return OtpVerifyResult.Locked();

        if (latestCode.ExpiresAt <= DateTime.UtcNow)
            return OtpVerifyResult.Expired();

        // Compare hash in constant time
        var candidateHash = ComputeHash(plainCode.Trim());
        bool matches = ConstantTimeEquals(candidateHash, latestCode.CodeHash);

        if (matches)
        {
            latestCode.IsUsed = true;
            await onVerifiedAsync();
            await _uow.SaveChangesAsync();
            return OtpVerifyResult.Success();
        }

        // Wrong code: increment failed attempts
        latestCode.FailedAttempts++;
        await _uow.SaveChangesAsync();

        if (latestCode.FailedAttempts >= MaxFailedAttempts)
        {
            _logger.LogWarning("OTP for user {UserId} locked after reaching max failed attempts ({Attempts})",
                user.Id, latestCode.FailedAttempts);
            return OtpVerifyResult.Locked();
        }

        int attemptsLeft = MaxFailedAttempts - latestCode.FailedAttempts;
        _logger.LogWarning("Invalid OTP attempt for user {UserId}. {AttemptsLeft} attempts left.",
            user.Id, attemptsLeft);

        return OtpVerifyResult.WrongCode(attemptsLeft);
    }

    private int GetRemainingCooldownSeconds(OtpCode latestCode)
    {
        var cooldownStr = _configuration["Otp:ResendCooldownSeconds"];
        var cooldownSec = int.TryParse(cooldownStr, out var sec) && sec > 0 ? sec : DefaultCooldownSeconds;

        var elapsed = DateTime.UtcNow - latestCode.CreatedAt;
        if (elapsed.TotalSeconds < cooldownSec)
            return (int)Math.Ceiling(cooldownSec - elapsed.TotalSeconds);

        return 0;
    }

    private string ComputeHash(string plainCode)
    {
        var secret = _configuration["Otp:HashKey"];
        if (string.IsNullOrWhiteSpace(secret))
            secret = FallbackHashKey;

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var dataBytes = Encoding.UTF8.GetBytes(plainCode);

        using var hmac = new HMACSHA256(keyBytes);
        var hashBytes = hmac.ComputeHash(dataBytes);
        return Convert.ToHexString(hashBytes);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}
