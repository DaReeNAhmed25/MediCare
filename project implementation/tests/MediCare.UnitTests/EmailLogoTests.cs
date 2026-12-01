using MediCare.Data;
using MediCare.Data.UnitOfWork;
using MediCare.Services.Interfaces;
using MediCare.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediCare.UnitTests;

public class EmailLogoTests
{
    private class CapturingEmailSender : IEmailSender
    {
        public List<(string To, string Subject, string HtmlBody)> Sent { get; } = new();

        public Task<bool> SendAsync(string to, string subject, string htmlBody)
        {
            Sent.Add((to, subject, htmlBody));
            return Task.FromResult(true);
        }
    }

    private class TestConfiguration : IConfiguration
    {
        private readonly Dictionary<string, string?> _data;
        public TestConfiguration(Dictionary<string, string?> data) => _data = data;
        public string? this[string key] { get => _data.TryGetValue(key, out var val) ? val : null; set => _data[key] = value; }
        public IEnumerable<IConfigurationSection> GetChildren() => Enumerable.Empty<IConfigurationSection>();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new NotImplementedException();
        public IConfigurationSection GetSection(string key) => throw new NotImplementedException();
    }

    private static ApplicationDbContext CreateInMemoryDb()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public void NotificationFactory_UsesPublicLogoUrl_InsteadOfPlusOrCid()
    {
        var email = NotificationFactory.CreateOtpEmail("Test User", "123456");

        Assert.Contains(NotificationFactory.DefaultLogoUrl, email.HtmlBody);
        Assert.DoesNotContain("cid:", email.HtmlBody);
        Assert.DoesNotContain(">+<", email.HtmlBody);
    }

    [Fact]
    public async Task NotificationService_OverridesLogoUrl_WhenCustomAppBaseUrlConfigured()
    {
        using var db = CreateInMemoryDb();
        var uow = new UnitOfWork(db);
        var sender = new CapturingEmailSender();
        var config = new TestConfiguration(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://clinic.example.com/"
        });
        var service = new NotificationService(uow, sender, NullLogger<NotificationService>.Instance, config);

        await service.SendOtpEmailAsync("u1", "patient@example.com", "Patient", "654321");

        var sent = Assert.Single(sender.Sent);
        Assert.Contains("src=\"https://clinic.example.com/images/logo.png\"", sent.HtmlBody);
        Assert.DoesNotContain(NotificationFactory.DefaultLogoUrl, sent.HtmlBody);
    }

    [Fact]
    public async Task NotificationService_UsesDefaultPublicLogoUrl_WhenAppBaseUrlNotConfigured()
    {
        using var db = CreateInMemoryDb();
        var uow = new UnitOfWork(db);
        var sender = new CapturingEmailSender();
        var config = new TestConfiguration(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = ""
        });
        var service = new NotificationService(uow, sender, NullLogger<NotificationService>.Instance, config);

        await service.SendOtpEmailAsync("u1", "patient@example.com", "Patient", "654321");

        var sent = Assert.Single(sender.Sent);
        Assert.Contains($"src=\"{NotificationFactory.DefaultLogoUrl}\"", sent.HtmlBody);
    }
}
