using MediCare.Data;
using MediCare.Data.Entities;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Account;
using MediCare.Services.Doctors;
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

public class DoctorExperienceTests
{
    private static ApplicationDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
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

    private static async Task<(AccountService AccountService, DoctorService DoctorService, Specialization Spec)> SetupServicesAsync(ApplicationDbContext db)
    {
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

        await roleManager.CreateAsync(new IdentityRole("Doctor"));

        var spec = new Specialization { Name = "Cardiology" };
        db.Specializations.Add(spec);
        await db.SaveChangesAsync();

        var uow = new UnitOfWork(db);
        var otpService = new OtpService(uow, userManager, new DummyNotificationService(), new TestConfiguration(), NullLogger<OtpService>.Instance);
        var accountService = new AccountService(uow, userManager, otpService, NullLogger<AccountService>.Instance);
        var doctorService = new DoctorService(uow, db, NullLogger<DoctorService>.Instance);

        return (accountService, doctorService, spec);
    }

    [Fact]
    public async Task RegisterDoctorAsync_PersistsYearsOfExperience_AndRejectsOutOfRange()
    {
        using var db = CreateInMemoryDbContext();
        var (accountService, doctorService, spec) = await SetupServicesAsync(db);

        var invalidLow = await accountService.RegisterDoctorAsync(new RegisterDoctorDto
        {
            FullName = "Dr. Negative",
            Email = "neg@example.com",
            Password = "Password#123",
            SpecializationId = spec.Id,
            Location = "Cairo",
            ConsultationFee = 300m,
            YearsOfExperience = -1,
            AcceptedPrivacyNotice = true
        });
        Assert.False(invalidLow.Succeeded);

        var invalidHigh = await accountService.RegisterDoctorAsync(new RegisterDoctorDto
        {
            FullName = "Dr. TooOld",
            Email = "high@example.com",
            Password = "Password#123",
            SpecializationId = spec.Id,
            Location = "Cairo",
            ConsultationFee = 300m,
            YearsOfExperience = 71,
            AcceptedPrivacyNotice = true
        });
        Assert.False(invalidHigh.Succeeded);

        var valid = await accountService.RegisterDoctorAsync(new RegisterDoctorDto
        {
            FullName = "Dr. Experienced",
            Email = "exp@example.com",
            Password = "Password#123",
            SpecializationId = spec.Id,
            Location = "New Cairo",
            ConsultationFee = 500m,
            RoomNumber = "101",
            YearsOfExperience = 14,
            AcceptedPrivacyNotice = true
        });
        Assert.True(valid.Succeeded);

        var doctor = await db.Doctors.FirstAsync();
        Assert.Equal(14, doctor.YearsOfExperience);
    }

    [Fact]
    public async Task UpdateDoctorProfileAsync_UpdatesYearsOfExperience_AndReflectsInDetailsAndSearch()
    {
        using var db = CreateInMemoryDbContext();
        var (_, doctorService, spec) = await SetupServicesAsync(db);

        var user = new ApplicationUser
        {
            Id = "doc-exp-1",
            UserName = "doc.exp@example.com",
            Email = "doc.exp@example.com",
            FullName = "Dr. Update Test",
            IsEmailVerified = true,
            EmailConfirmed = true
        };
        db.Users.Add(user);

        var doctor = new Doctor
        {
            UserId = user.Id,
            SpecializationId = spec.Id,
            Location = "Maadi",
            ConsultationFee = 400m,
            YearsOfExperience = 5
        };
        db.Doctors.Add(doctor);
        await db.SaveChangesAsync();

        var invalidUpdate = await doctorService.UpdateDoctorProfileAsync(new UpdateDoctorProfileDto
        {
            DoctorId = doctor.Id,
            UserId = user.Id,
            FullName = user.FullName,
            SpecializationId = spec.Id,
            Location = "Maadi",
            ConsultationFee = 400m,
            YearsOfExperience = -2
        });
        Assert.False(invalidUpdate.Succeeded);

        var validUpdate = await doctorService.UpdateDoctorProfileAsync(new UpdateDoctorProfileDto
        {
            DoctorId = doctor.Id,
            UserId = user.Id,
            FullName = user.FullName,
            SpecializationId = spec.Id,
            Location = "New Cairo",
            ConsultationFee = 450m,
            RoomNumber = "205",
            YearsOfExperience = 12
        });
        Assert.True(validUpdate.Succeeded);

        var details = await doctorService.GetDoctorDetailsAsync(doctor.Id);
        Assert.NotNull(details);
        Assert.Equal(12, details!.YearsOfExperience);

        var search = await doctorService.SearchDoctorsAsync(new DoctorFilterDto { SearchTerm = "Update Test" });
        var item = Assert.Single(search.Items);
        Assert.Equal(12, item.YearsOfExperience);
    }
}
