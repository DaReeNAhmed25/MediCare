using System.Net;
using System.Text.RegularExpressions;
using MediCare.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MediCare.Tests;

public class AdminLoginRedirectTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public AdminLoginRedirectTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabaseSeeded();
    }

    [Fact]
    public async Task Login_UserWithPatientAndAdminRoles_RedirectsToAdmin()
    {
        var userId = $"multi-admin-{Guid.NewGuid():N}";
        var email = $"{userId}@medicare.test";

        using (var scope = _factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                Email = email,
                FullName = "Promoted Admin",
                IsEmailVerified = true,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow
            };
            Assert.True((await userManager.CreateAsync(user, "AdminPass#123")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "Patient")).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, "Admin")).Succeeded);
        }

        var client = _factory.CreateClientForRole("Anonymous");
        var getLogin = await client.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.OK, getLogin.StatusCode);

        var html = await getLogin.Content.ReadAsStringAsync();
        var tokenMatch = Regex.Match(html, @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.True(tokenMatch.Success);

        var postLogin = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = tokenMatch.Groups[1].Value,
            ["Email"] = email,
            ["Password"] = "AdminPass#123",
            ["RememberMe"] = "false"
        }));

        Assert.Equal(HttpStatusCode.Redirect, postLogin.StatusCode);
        Assert.Equal("/Admin", postLogin.Headers.Location?.ToString());
    }
}
