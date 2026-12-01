using System.Net;
using System.Text.RegularExpressions;
using MediCare.Data;
using MediCare.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MediCare.Tests;

public class ChangePasswordTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public ChangePasswordTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseSeeded();
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(
            html,
            @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""",
            RegexOptions.IgnoreCase);
        Assert.True(match.Success, "Could not find __RequestVerificationToken in HTML response.");
        return match.Groups[1].Value;
    }

    private static string ExtractOtpFromHtmlEmail(string html)
    {
        var match = Regex.Match(html, @">(\d{6})<");
        Assert.True(match.Success, "Could not extract 6-digit OTP from sent HTML email.");
        return match.Groups[1].Value;
    }

    [Fact]
    public async Task Anonymous_GetChangePassword_IsRejected()
    {
        var client = _factory.CreateClientForRole("Anonymous");
        var response = await client.GetAsync("/Account/ChangePassword");

        Assert.True(
            response.StatusCode == HttpStatusCode.Unauthorized ||
            (response.StatusCode == HttpStatusCode.Redirect &&
             response.Headers.Location?.ToString().Contains("/Account/Login") == true),
            $"Expected 401 Unauthorized or 302 Redirect to Login, got {response.StatusCode}");
    }

    [Fact]
    public async Task Admin_GetChangePassword_IsForbidden()
    {
        var client = _factory.CreateClientForRole("Admin", "test-admin-1");
        var response = await client.GetAsync("/Account/ChangePassword");

        Assert.True(
            response.StatusCode == HttpStatusCode.Forbidden ||
            (response.StatusCode == HttpStatusCode.Redirect &&
             response.Headers.Location?.ToString().Contains("AccessDenied") == true),
            $"Expected Forbidden or Redirect to AccessDenied, got {response.StatusCode}");
    }

    [Theory]
    [InlineData("Doctor", "test-doc-1")]
    [InlineData("Patient", "test-pat-1")]
    public async Task DoctorAndPatient_GetChangePassword_ReturnsOk(string role, string userId)
    {
        var client = _factory.CreateClientForRole(role, userId);
        var response = await client.GetAsync("/Account/ChangePassword");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Change Password", html);
        Assert.Contains("Send OTP Code", html);
    }

    [Theory]
    [InlineData("Doctor")]
    [InlineData("Patient")]
    public async Task DoctorAndPatient_CanRequestOtpAndChangePasswordEndToEnd(string role)
    {
        var userId = $"pwd-e2e-{role.ToLowerInvariant()}-{Guid.NewGuid():N}";
        var email = $"{userId}@medicare.test";

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                Email = email,
                FullName = $"{role} Password Tester",
                IsEmailVerified = true,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow
            };
            var createResult = await userManager.CreateAsync(user, "InitialPass#123");
            Assert.True(createResult.Succeeded);
            var roleResult = await userManager.AddToRoleAsync(user, role);
            Assert.True(roleResult.Succeeded);
        }

        var client = _factory.CreateClientForRole(role, userId);

        // 1. Load ChangePassword page and extract antiforgery token
        var getResp = await client.GetAsync("/Account/ChangePassword");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var getHtml = await getResp.Content.ReadAsStringAsync();
        var token1 = ExtractAntiforgeryToken(getHtml);

        // 2. Request OTP
        var sendResp = await client.PostAsync("/Account/SendChangePasswordOtp", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token1
        }));
        Assert.Equal(HttpStatusCode.Redirect, sendResp.StatusCode);

        // 3. Extract 6-digit OTP sent to FakeEmailSender
        string plainOtp;
        lock (_factory.FakeEmailSender.SentEmails)
        {
            var sent = _factory.FakeEmailSender.SentEmails
                .LastOrDefault(e => string.Equals(e.To, email, StringComparison.OrdinalIgnoreCase));
            Assert.False(string.IsNullOrEmpty(sent.Body), $"Expected password change OTP email sent to {email}.");
            plainOtp = ExtractOtpFromHtmlEmail(sent.Body);
        }

        // 4. Reload ChangePassword page (to get fresh token + active OTP state)
        var getResp2 = await client.GetAsync("/Account/ChangePassword");
        Assert.Equal(HttpStatusCode.OK, getResp2.StatusCode);
        var getHtml2 = await getResp2.Content.ReadAsStringAsync();
        var token2 = ExtractAntiforgeryToken(getHtml2);

        // 5. Submit ChangePassword form with CurrentPassword, NewPassword, and OTP
        var changeResp = await client.PostAsync("/Account/ChangePassword", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token2,
            ["CurrentPassword"] = "InitialPass#123",
            ["NewPassword"] = "UpdatedPass#789",
            ["ConfirmNewPassword"] = "UpdatedPass#789",
            ["OtpCode"] = plainOtp
        }));

        Assert.Equal(HttpStatusCode.Redirect, changeResp.StatusCode);
        var expectedRedirect = role == "Doctor" ? "/Doctors/Edit" : "/Patient/Profile";
        Assert.Contains(expectedRedirect, changeResp.Headers.Location?.ToString());

        // 6. Verify in database that password changed and OTP was marked used
        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var updatedUser = await userManager.FindByIdAsync(userId);
            Assert.NotNull(updatedUser);
            Assert.False(await userManager.CheckPasswordAsync(updatedUser!, "InitialPass#123"));
            Assert.True(await userManager.CheckPasswordAsync(updatedUser!, "UpdatedPass#789"));

            var otpRow = db.OtpCodes.OrderByDescending(o => o.CreatedAt).First(o => o.UserId == userId);
            Assert.True(otpRow.IsUsed);

            var notifRow = db.Notifications.OrderByDescending(n => n.CreatedAt).First(n => n.UserId == userId);
            Assert.Equal("PasswordChangeOtp", notifRow.Type);
            Assert.Equal(NotificationStatus.Sent, notifRow.Status);
        }
    }
}
