using MediCare.Data;
using MediCare.Data.Entities;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Account;
using MediCare.Services.Interfaces;
using MediCare.Services.Otp;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MediCare.UnitTests;

public class AccountServiceChangePasswordTests
{
    private static ApplicationDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        return new ApplicationDbContext(options);
    }

    private class FakeNotificationService : INotificationService
    {
        public List<(string UserId, string ToEmail, string PlainOtp)> SentPasswordOtps { get; } = new();

        public Task<bool> SendOtpEmailAsync(string userId, string toEmail, string toName, string plainOtp)
            => Task.FromResult(true);

        public Task<bool> SendPasswordChangeOtpEmailAsync(string userId, string toEmail, string toName, string plainOtp)
        {
            SentPasswordOtps.Add((userId, toEmail, plainOtp));
            return Task.FromResult(true);
        }

        public Task<bool> SendBookingReceivedPatientAsync(string userId, string toEmail, string toName, string doctorName, DateOnly date, TimeSpan startTime, TimeSpan endTime, string? room, decimal fee) => Task.FromResult(true);
        public Task<bool> SendBookingReceivedDoctorAsync(string userId, string toEmail, string doctorName, string patientName, string patientCode, DateOnly date, TimeSpan startTime, TimeSpan endTime, string? notes) => Task.FromResult(true);
        public Task<bool> SendAppointmentConfirmedAsync(string userId, string toEmail, string recipientName, string doctorName, DateOnly date, TimeSpan startTime, TimeSpan endTime, string? room) => Task.FromResult(true);
        public Task<bool> SendAppointmentRejectedAsync(string userId, string toEmail, string recipientName, string doctorName, DateOnly date, TimeSpan startTime, TimeSpan endTime, string? reason) => Task.FromResult(true);
        public Task<bool> SendAppointmentCancelledAsync(string userId, string toEmail, string recipientName, string otherPartyName, DateOnly date, TimeSpan startTime, TimeSpan endTime, string cancelledBy) => Task.FromResult(true);
        public Task<bool> SendAppointmentRescheduledAsync(string userId, string toEmail, string recipientName, string otherPartyName, DateOnly newDate, TimeSpan newStartTime, TimeSpan newEndTime) => Task.FromResult(true);
        public Task<bool> SendReminderAsync(string userId, string toEmail, string recipientName, string doctorName, DateOnly date, TimeSpan startTime, TimeSpan endTime, string? room) => Task.FromResult(true);
    }

    private class TestConfiguration : IConfiguration
    {
        private readonly Dictionary<string, string?> _data = new()
        {
            ["Otp:ResendCooldownSeconds"] = "60",
            ["Otp:HashKey"] = "Test_Secret_HMAC_Key_For_Unit_Testing_12345"
        };
        public string? this[string key] { get => _data.TryGetValue(key, out var val) ? val : null; set => _data[key] = value; }
        public IEnumerable<IConfigurationSection> GetChildren() => Enumerable.Empty<IConfigurationSection>();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new NotImplementedException();
        public IConfigurationSection GetSection(string key) => throw new NotImplementedException();
    }

    private static (UserManager<ApplicationUser> UserManager, RoleManager<IdentityRole> RoleManager) CreateIdentityManagers(ApplicationDbContext db)
    {
        var userStore = new UserStore<ApplicationUser, IdentityRole, ApplicationDbContext>(db);
        var identityOptions = Options.Create(new IdentityOptions
        {
            Password = new PasswordOptions
            {
                RequireDigit = true,
                RequiredLength = 8,
                RequireNonAlphanumeric = false,
                RequireUppercase = true,
                RequireLowercase = true
            }
        });
        var passwordHasher = new PasswordHasher<ApplicationUser>();
        var userValidators = new List<IUserValidator<ApplicationUser>> { new UserValidator<ApplicationUser>() };
        var passwordValidators = new List<IPasswordValidator<ApplicationUser>> { new PasswordValidator<ApplicationUser>() };
        var keyNormalizer = new UpperInvariantLookupNormalizer();
        var errors = new IdentityErrorDescriber();
        var services = new ServiceCollection().BuildServiceProvider();

        var userManager = new UserManager<ApplicationUser>(
            userStore, identityOptions, passwordHasher, userValidators, passwordValidators,
            keyNormalizer, errors, services, NullLogger<UserManager<ApplicationUser>>.Instance);

        var roleStore = new RoleStore<IdentityRole, ApplicationDbContext>(db);
        var roleManager = new RoleManager<IdentityRole>(
            roleStore,
            new List<IRoleValidator<IdentityRole>> { new RoleValidator<IdentityRole>() },
            keyNormalizer,
            errors,
            NullLogger<RoleManager<IdentityRole>>.Instance);

        return (userManager, roleManager);
    }

    private static async Task<(AccountService AccountService, OtpService OtpService, UserManager<ApplicationUser> UserManager, FakeNotificationService Notif, ApplicationUser User)>
        SetupUserInRoleAsync(ApplicationDbContext db, string roleName)
    {
        var (userManager, roleManager) = CreateIdentityManagers(db);
        await roleManager.CreateAsync(new IdentityRole(roleName));

        var user = new ApplicationUser
        {
            Id = $"{roleName.ToLowerInvariant()}-1",
            UserName = $"{roleName.ToLowerInvariant()}@example.com",
            Email = $"{roleName.ToLowerInvariant()}@example.com",
            FullName = $"Test {roleName}",
            IsEmailVerified = true,
            EmailConfirmed = true
        };
        await userManager.CreateAsync(user, "OldPass#123");
        await userManager.AddToRoleAsync(user, roleName);

        var uow = new UnitOfWork(db);
        var notif = new FakeNotificationService();
        var config = new TestConfiguration();
        var otpService = new OtpService(uow, userManager, notif, config, NullLogger<OtpService>.Instance);
        var accountService = new AccountService(uow, userManager, otpService, NullLogger<AccountService>.Instance);

        return (accountService, otpService, userManager, notif, user);
    }

    [Theory]
    [InlineData("Doctor")]
    [InlineData("Patient")]
    public async Task ChangePasswordWithOtpAsync_ValidInputsAndOtp_UpdatesPasswordAndConsumesOtp(string role)
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, otpService, userManager, notif, user) = await SetupUserInRoleAsync(db, role);

        var sendResult = await otpService.SendPasswordChangeOtpAsync(user.Id);
        Assert.Equal(OtpStatus.Success, sendResult.Status);
        var otp = Assert.Single(notif.SentPasswordOtps).PlainOtp;

        var changeResult = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "NewPass#456", otp);

        Assert.True(changeResult.Succeeded);

        var refreshed = await userManager.FindByIdAsync(user.Id);
        Assert.False(await userManager.CheckPasswordAsync(refreshed!, "OldPass#123"));
        Assert.True(await userManager.CheckPasswordAsync(refreshed!, "NewPass#456"));

        // Reusing the same OTP must fail
        var reuseResult = await accountService.ChangePasswordWithOtpAsync(user.Id, "NewPass#456", "ThirdPass#789", otp);
        Assert.False(reuseResult.Succeeded);
        Assert.Equal("OtpCode", reuseResult.FieldName);
    }

    [Fact]
    public async Task ChangePasswordWithOtpAsync_AdminRole_IsRejected()
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, otpService, _, notif, user) = await SetupUserInRoleAsync(db, "Admin");

        await otpService.SendPasswordChangeOtpAsync(user.Id);
        var otp = notif.SentPasswordOtps[0].PlainOtp;

        var result = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "NewPass#456", otp);

        Assert.False(result.Succeeded);
        Assert.Contains("Doctor and Patient", result.Error);
    }

    [Fact]
    public async Task ChangePasswordWithOtpAsync_WrongCurrentPassword_DoesNotConsumeOtp()
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, otpService, _, notif, user) = await SetupUserInRoleAsync(db, "Patient");

        await otpService.SendPasswordChangeOtpAsync(user.Id);
        var otp = notif.SentPasswordOtps[0].PlainOtp;

        var wrongCurrentResult = await accountService.ChangePasswordWithOtpAsync(user.Id, "WrongPass#999", "NewPass#456", otp);
        Assert.False(wrongCurrentResult.Succeeded);
        Assert.Equal("CurrentPassword", wrongCurrentResult.FieldName);

        // The OTP must still be valid and unused!
        var retryWithCorrectCurrent = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "NewPass#456", otp);
        Assert.True(retryWithCorrectCurrent.Succeeded);
    }

    [Fact]
    public async Task ChangePasswordWithOtpAsync_WeakNewPassword_DoesNotConsumeOtp()
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, otpService, _, notif, user) = await SetupUserInRoleAsync(db, "Doctor");

        await otpService.SendPasswordChangeOtpAsync(user.Id);
        var otp = notif.SentPasswordOtps[0].PlainOtp;

        var weakResult = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "weak", otp);
        Assert.False(weakResult.Succeeded);
        Assert.Equal("NewPassword", weakResult.FieldName);

        // Same OTP should still work once a strong password is provided
        var validRetry = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "StrongPass#456", otp);
        Assert.True(validRetry.Succeeded);
    }

    [Fact]
    public async Task ChangePasswordWithOtpAsync_WrongOtp_KeepsOldPasswordAndDecrementsAttempts()
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, otpService, userManager, notif, user) = await SetupUserInRoleAsync(db, "Patient");

        await otpService.SendPasswordChangeOtpAsync(user.Id);
        var validOtp = notif.SentPasswordOtps[0].PlainOtp;
        var wrongOtp = validOtp == "123456" ? "654321" : "123456";

        var result = await accountService.ChangePasswordWithOtpAsync(user.Id, "OldPass#123", "NewPass#456", wrongOtp);

        Assert.False(result.Succeeded);
        Assert.Equal("OtpCode", result.FieldName);
        Assert.Contains("4 attempt(s) remaining", result.Error);

        var refreshed = await userManager.FindByIdAsync(user.Id);
        Assert.True(await userManager.CheckPasswordAsync(refreshed!, "OldPass#123"));
    }
}
