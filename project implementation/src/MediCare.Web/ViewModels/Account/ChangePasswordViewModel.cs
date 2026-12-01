using System.ComponentModel.DataAnnotations;

namespace MediCare.Web.ViewModels.Account;

public class ChangePasswordViewModel
{
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Current password is required.")]
    [DataType(DataType.Password)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "New password is required.")]
    [StringLength(100, MinimumLength = 8, ErrorMessage = "New password must be at least 8 characters.")]
    [DataType(DataType.Password)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please confirm your new password.")]
    [DataType(DataType.Password)]
    [Compare("NewPassword", ErrorMessage = "The new password and confirmation password do not match.")]
    [Display(Name = "Confirm new password")]
    public string ConfirmNewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Please enter the 6-digit OTP verification code.")]
    [RegularExpression(@"^\d{6}$", ErrorMessage = "The verification code must be exactly 6 digits.")]
    [StringLength(6, MinimumLength = 6, ErrorMessage = "The verification code must be exactly 6 digits.")]
    [Display(Name = "6-digit OTP code")]
    public string OtpCode { get; set; } = string.Empty;

    public int CooldownSecondsRemaining { get; set; }

    public bool HasActiveOtp { get; set; }
}
