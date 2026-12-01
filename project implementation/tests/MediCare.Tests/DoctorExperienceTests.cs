using System.Net;
using System.Text.RegularExpressions;
using MediCare.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MediCare.Tests;

public class DoctorExperienceTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public DoctorExperienceTests(CustomWebApplicationFactory factory)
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

    [Fact]
    public async Task RegisterDoctor_SavesYearsOfExperience_InDatabase()
    {
        var client = _factory.CreateClientForRole("Anonymous");

        var getResp = await client.GetAsync("/Account/RegisterDoctor");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var html = await getResp.Content.ReadAsStringAsync();
        Assert.Contains("YearsOfExperience", html);

        var token = ExtractAntiforgeryToken(html);
        var email = $"doc.exp.{Guid.NewGuid():N}@medicare.test";

        int specId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            specId = await db.Specializations.Select(s => s.Id).FirstAsync();
        }

        var postResp = await client.PostAsync("/Account/RegisterDoctor", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["FullName"] = "Dr. Experience Tester",
            ["Email"] = email,
            ["Password"] = "Password#123",
            ["ConfirmPassword"] = "Password#123",
            ["SpecializationId"] = specId.ToString(),
            ["Location"] = "New Cairo",
            ["ConsultationFee"] = "550",
            ["RoomNumber"] = "301",
            ["YearsOfExperience"] = "11",
            ["AcceptedPrivacyNotice"] = "true"
        }));

        Assert.Equal(HttpStatusCode.Redirect, postResp.StatusCode);
        Assert.Contains("/Account/VerifyOtp", postResp.Headers.Location?.ToString());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var savedDoctor = await db.Doctors
                .Include(d => d.User)
                .FirstOrDefaultAsync(d => d.User.Email == email);
            Assert.NotNull(savedDoctor);
            Assert.Equal(11, savedDoctor!.YearsOfExperience);
        }
    }

    [Fact]
    public async Task DoctorSettingsEdit_UpdatesYearsOfExperience_AndDisplaysOnProfileDetails()
    {
        var client = _factory.CreateClientForRole("Doctor", "test-doc-2");

        var editGet = await client.GetAsync("/Doctors/Edit");
        Assert.Equal(HttpStatusCode.OK, editGet.StatusCode);
        var editHtml = await editGet.Content.ReadAsStringAsync();
        Assert.Contains("YearsOfExperience", editHtml);

        var token = ExtractAntiforgeryToken(editHtml);

        int doctorId;
        int specId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var doc = await db.Doctors.FirstAsync(d => d.UserId == "test-doc-2");
            doctorId = doc.Id;
            specId = doc.SpecializationId;
        }

        var editPost = await client.PostAsync("/Doctors/Edit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["DoctorId"] = doctorId.ToString(),
            ["UserId"] = "test-doc-2",
            ["FullName"] = "Dr. Hany Nabil",
            ["PhoneNumber"] = "+20 100 123 4567",
            ["SpecializationId"] = specId.ToString(),
            ["Location"] = "Branch Clinic",
            ["ConsultationFee"] = "350",
            ["RoomNumber"] = "202",
            ["YearsOfExperience"] = "9"
        }));

        Assert.Equal(HttpStatusCode.Redirect, editPost.StatusCode);

        var detailsGet = await client.GetAsync($"/Doctors/Details/{doctorId}");
        Assert.Equal(HttpStatusCode.OK, detailsGet.StatusCode);
        var detailsHtml = await detailsGet.Content.ReadAsStringAsync();
        Assert.Contains("9 years", detailsHtml);
    }
}
