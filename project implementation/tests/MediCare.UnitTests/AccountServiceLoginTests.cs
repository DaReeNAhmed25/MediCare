using MediCare.Data;
using MediCare.Data.Entities;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Account;
using MediCare.Services.Interfaces;
using MediCare.Services.Otp;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MediCare.UnitTests;

public class AccountServiceLoginTests
{
    private static ApplicationDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        return new ApplicationDbContext(options);
    }

    private class DummyNotificationService : INotificationService
    {
        public Task<bool> SendOtpEmailAsync(string userId, string toEmail, string toName, string plainOtp) => Task.FromResult(true);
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
        public string? this[string key] { get => null; set { } }
        public IEnumerable<IConfigurationSection> GetChildren() => Enumerable.Empty<IConfigurationSection>();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new NotImplementedException();
        public IConfigurationSection GetSection(string key) => throw new NotImplementedException();
    }

    [Fact]
    public async Task LoginAsync_UserWithPatientAndAdminRoles_PrioritizesAdminRole()
    {
        using var db = CreateInMemoryDbContext();
        var keyNormalizer = new UpperInvariantLookupNormalizer();
        var errors = new IdentityErrorDescriber();

        var userManager = new UserManager<ApplicationUser>(
            new UserStore<ApplicationUser, IdentityRole, ApplicationDbContext>(db),
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            new List<IUserValidator<ApplicationUser>> { new UserValidator<ApplicationUser>() },
            new List<IPasswordValidator<ApplicationUser>> { new PasswordValidator<ApplicationUser>() },
            keyNormalizer,
            errors,
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<ApplicationUser>>.Instance);

        var roleManager = new RoleManager<IdentityRole>(
            new RoleStore<IdentityRole, ApplicationDbContext>(db),
            new List<IRoleValidator<IdentityRole>> { new RoleValidator<IdentityRole>() },
            keyNormalizer,
            errors,
            NullLogger<RoleManager<IdentityRole>>.Instance);

        await roleManager.CreateAsync(new IdentityRole("Patient"));
        await roleManager.CreateAsync(new IdentityRole("Admin"));

        var user = new ApplicationUser
        {
            Id = "multi-role-admin",
            UserName = "multi.admin@example.com",
            Email = "multi.admin@example.com",
            FullName = "Multi Role Admin",
            IsEmailVerified = true,
            EmailConfirmed = true
        };
        await userManager.CreateAsync(user, "AdminPass#123");

        // Patient assigned first, Admin assigned second (matching registered-then-promoted scenario)
        await userManager.AddToRoleAsync(user, "Patient");
        await userManager.AddToRoleAsync(user, "Admin");

        var uow = new UnitOfWork(db);
        var otpService = new OtpService(uow, userManager, new DummyNotificationService(), new TestConfiguration(), NullLogger<OtpService>.Instance);
        var accountService = new AccountService(uow, userManager, otpService, NullLogger<AccountService>.Instance);

        var loginResult = await accountService.LoginAsync("multi.admin@example.com", "AdminPass#123");

        Assert.True(loginResult.Succeeded);
        Assert.Equal("Admin", loginResult.Role);
    }
}
