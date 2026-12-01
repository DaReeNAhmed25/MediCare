using MediCare.Data.Entities;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MediCare.Services.Account;

/// <summary>
/// Handles registration and login business logic.
/// SignInManager is intentionally NOT injected here: it carries ASP.NET Core hosting
/// dependencies.  The controller calls SignInManager.PasswordSignInAsync directly after
/// this service returns a successful LoginResult.
/// </summary>
public class AccountService : IAccountService
{
    private readonly IUnitOfWork _uow;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IOtpService _otpService;
    private readonly ILogger<AccountService> _logger;

    public AccountService(
        IUnitOfWork uow,
        UserManager<ApplicationUser> userManager,
        IOtpService otpService,
        ILogger<AccountService> logger)
    {
        _uow = uow;
        _userManager = userManager;
        _otpService = otpService;
        _logger = logger;
    }

    // ── Register Patient ──────────────────────────────────────────────────────

    public async Task<ServiceResult> RegisterPatientAsync(RegisterPatientDto dto)
    {
        if (!dto.AcceptedPrivacyNotice)
            return ServiceResult.Fail("You must accept the privacy notice to register.");

        // Check email uniqueness before starting a transaction
        if (await _userManager.FindByEmailAsync(dto.Email) is not null)
            return ServiceResult.Fail("An account with this email already exists.");

        await _uow.BeginTransactionAsync();
        try
        {
            var user = new ApplicationUser
            {
                UserName = dto.Email,
                Email = dto.Email,
                FullName = dto.FullName,
                IsEmailVerified = false,   // must verify via OTP (Task 2B)
                CreatedAt = DateTime.UtcNow
            };

            var result = await _userManager.CreateAsync(user, dto.Password);
            if (!result.Succeeded)
            {
                await _uow.RollbackAsync();
                return ServiceResult.Fail(string.Join(" ", result.Errors.Select(e => e.Description)));
            }

            await _userManager.AddToRoleAsync(user, "Patient");

            // Generate a unique patient code
            var code = await _uow.Patients.GeneratePatientCodeAsync();

            var patient = new Patient
            {
                UserId = user.Id,
                PatientCode = code,
                PhoneNumber = dto.PhoneNumber,
                DateOfBirth = dto.DateOfBirth,
                BloodGroup = dto.BloodGroup,
                Allergies = dto.Allergies,
                MedicalHistory = dto.MedicalHistory
            };

            await _uow.Patients.AddAsync(patient);
            await _uow.SaveChangesAsync();
            await _uow.CommitAsync();

            _logger.LogInformation("Patient registered: {Email} ({Code})", dto.Email, code);

            // Step 5: Send initial OTP for email verification (registration succeeds even if email delivery fails)
            try
            {
                await _otpService.SendOtpAsync(user.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send initial registration OTP to patient {Email}", dto.Email);
            }

            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            await _uow.RollbackAsync();
            _logger.LogError(ex, "Error registering patient {Email}", dto.Email);
            return ServiceResult.Fail("An unexpected error occurred. Please try again.");
        }
    }

    // ── Register Doctor ───────────────────────────────────────────────────────

    public async Task<ServiceResult> RegisterDoctorAsync(RegisterDoctorDto dto)
    {
        if (!dto.AcceptedPrivacyNotice)
            return ServiceResult.Fail("You must accept the privacy notice to register.");

        if (dto.YearsOfExperience < 0 || dto.YearsOfExperience > 70)
            return ServiceResult.Fail("Years of experience must be between 0 and 70.");

        if (await _userManager.FindByEmailAsync(dto.Email) is not null)
            return ServiceResult.Fail("An account with this email already exists.");

        await _uow.BeginTransactionAsync();
        try
        {
            var user = new ApplicationUser
            {
                UserName = dto.Email,
                Email = dto.Email,
                FullName = dto.FullName,
                IsEmailVerified = false,
                CreatedAt = DateTime.UtcNow
            };

            var result = await _userManager.CreateAsync(user, dto.Password);
            if (!result.Succeeded)
            {
                await _uow.RollbackAsync();
                return ServiceResult.Fail(string.Join(" ", result.Errors.Select(e => e.Description)));
            }

            await _userManager.AddToRoleAsync(user, "Doctor");

            var doctor = new Doctor
            {
                UserId = user.Id,
                SpecializationId = dto.SpecializationId,
                Location = dto.Location,
                ConsultationFee = dto.ConsultationFee,
                RoomNumber = dto.RoomNumber,
                YearsOfExperience = dto.YearsOfExperience,
                ProfileImage = dto.ProfileImagePath
            };

            await _uow.Doctors.AddAsync(doctor);
            await _uow.SaveChangesAsync();
            await _uow.CommitAsync();

            _logger.LogInformation("Doctor registered: {Email}", dto.Email);

            // Step 5: Send initial OTP for email verification (registration succeeds even if email delivery fails)
            try
            {
                await _otpService.SendOtpAsync(user.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send initial registration OTP to doctor {Email}", dto.Email);
            }

            return ServiceResult.Ok();
        }
        catch (Exception ex)
        {
            await _uow.RollbackAsync();
            _logger.LogError(ex, "Error registering doctor {Email}", dto.Email);
            return ServiceResult.Fail("An unexpected error occurred. Please try again.");
        }
    }

    // ── Login (pre-checks only — actual sign-in is done by SignInManager in the controller) ──

    public async Task<LoginResult> LoginAsync(string email, string password)
    {
        // Find user ignoring query filter so soft-deleted accounts can be identified and rejected specifically
        var normalizedEmail = email.ToUpperInvariant();
        var user = await _userManager.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail);

        if (user is null)
            return LoginResult.Fail("Invalid email or password.");

        // Refuse soft-deleted accounts
        if (user.IsDeleted)
            return LoginResult.Deleted();

        // Refuse suspended accounts
        if (user.IsSuspended)
            return LoginResult.Suspended();

        // Refuse unverified accounts
        if (!user.IsEmailVerified)
            return LoginResult.Unverified();

        // Check lockout
        if (await _userManager.IsLockedOutAsync(user))
            return LoginResult.Locked();

        // Check password manually (SignInManager.PasswordSignInAsync is done in controller)
        if (!await _userManager.CheckPasswordAsync(user, password))
        {
            // Increment failed access count for lockout
            await _userManager.AccessFailedAsync(user);
            if (await _userManager.IsLockedOutAsync(user))
                return LoginResult.Locked();
            return LoginResult.Fail("Invalid email or password.");
        }

        // Reset failed count on success
        await _userManager.ResetAccessFailedCountAsync(user);

        // Get role for redirect, prioritizing highest role (Admin > Doctor > Patient)
        // in case an account holds multiple entries in AspNetUserRoles.
        var roles = await _userManager.GetRolesAsync(user);
        var role = roles.Any(r => string.Equals(r, "Admin", StringComparison.OrdinalIgnoreCase))
            ? "Admin"
            : roles.Any(r => string.Equals(r, "Doctor", StringComparison.OrdinalIgnoreCase))
                ? "Doctor"
                : roles.FirstOrDefault() ?? "Patient";

        return LoginResult.Ok(role, user.Id);
    }

    // ── Change Password with OTP (Doctor & Patient) ───────────────────────────

    public async Task<ChangePasswordResult> ChangePasswordWithOtpAsync(
        string userId,
        string currentPassword,
        string newPassword,
        string otpCode)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null || user.IsDeleted || user.IsSuspended)
            return ChangePasswordResult.Fail("Account is unavailable or suspended.");

        var isAllowedRole = await _userManager.IsInRoleAsync(user, "Doctor")
                         || await _userManager.IsInRoleAsync(user, "Patient");
        if (!isAllowedRole)
            return ChangePasswordResult.Fail("Password change with OTP verification is only enabled for Doctor and Patient accounts.");

        // Validate current password and new password strength BEFORE touching/consuming OTP attempts
        if (!await _userManager.CheckPasswordAsync(user, currentPassword))
            return ChangePasswordResult.Fail("Current password is incorrect.", "CurrentPassword");

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
            return ChangePasswordResult.Fail("New password must be different from your current password.", "NewPassword");

        foreach (var validator in _userManager.PasswordValidators)
        {
            var validation = await validator.ValidateAsync(_userManager, user, newPassword);
            if (!validation.Succeeded)
            {
                return ChangePasswordResult.Fail(
                    string.Join(" ", validation.Errors.Select(e => e.Description)),
                    "NewPassword");
            }
        }

        // Verify OTP and apply password change in one transaction so failed password updates never burn a valid OTP,
        // while failed OTP attempts are still committed to enforce the 5-attempt lockout rule.
        await _uow.BeginTransactionAsync();
        try
        {
            var otpResult = await _otpService.VerifyPasswordChangeOtpAsync(user.Id, otpCode);
            if (otpResult.Status != OtpStatus.Success)
            {
                await _uow.CommitAsync();
                return otpResult.Status switch
                {
                    OtpStatus.WrongCode => ChangePasswordResult.Fail(
                        $"Invalid verification code. You have {otpResult.AttemptsLeft} attempt(s) remaining.",
                        "OtpCode"),
                    OtpStatus.Locked => ChangePasswordResult.Fail(
                        "Too many wrong attempts. This verification code has been locked. Please request a new code.",
                        "OtpCode"),
                    OtpStatus.Expired => ChangePasswordResult.Fail(
                        "Verification code has expired or has not been requested yet. Please request a new code.",
                        "OtpCode"),
                    _ => ChangePasswordResult.Fail("Unable to verify code. Please request a new code.", "OtpCode")
                };
            }

            var changeResult = await _userManager.ChangePasswordAsync(user, currentPassword, newPassword);
            if (!changeResult.Succeeded)
            {
                await _uow.RollbackAsync();
                return ChangePasswordResult.Fail(
                    string.Join(" ", changeResult.Errors.Select(e => e.Description)),
                    "NewPassword");
            }

            await _uow.CommitAsync();
            _logger.LogInformation("User {UserId} changed password successfully with OTP verification", user.Id);
            return ChangePasswordResult.Ok();
        }
        catch (Exception ex)
        {
            await _uow.RollbackAsync();
            _logger.LogError(ex, "Error changing password for user {UserId}", userId);
            return ChangePasswordResult.Fail("An unexpected error occurred while updating your password. Please try again.");
        }
    }
}
