using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Database.Providers.Sqlite;
using Jellyfin.Server.Implementations.Devices;
using Jellyfin.Server.Implementations.Security;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Devices;

public sealed class DeviceManagerCapabilitiesTests : IDisposable
{
    private const string AppName = "Jellyfin Android TV";
    private const string LoginDeviceId = "login-id";
    private const string SessionDeviceId = "session-id";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<JellyfinDbContext> _dbOptions;
    private readonly IDbContextFactory<JellyfinDbContext> _dbFactory;
    private readonly User _user = new("test", "default", "default");
    private readonly DeviceManager _deviceManager;
    private readonly AuthorizationContext _authorizationContext;

    public DeviceManagerCapabilitiesTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _dbOptions = new DbContextOptionsBuilder<JellyfinDbContext>().UseSqlite(_connection).Options;

        using (var context = CreateDbContext())
        {
            context.Database.EnsureCreated();
            context.Users.Add(_user);
            context.SaveChanges();
        }

        var factory = new Mock<IDbContextFactory<JellyfinDbContext>>();
        factory.Setup(f => f.CreateDbContext()).Returns(CreateDbContext);
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateDbContext);
        _dbFactory = factory.Object;

        var configurationManager = new Mock<IServerConfigurationManager>();
        configurationManager.Setup(c => c.Configuration).Returns(new ServerConfiguration());

        _deviceManager = new DeviceManager(_dbFactory, Mock.Of<IUserManager>());
        _authorizationContext = new AuthorizationContext(
            _dbFactory,
            Mock.Of<IUserManager>(),
            _deviceManager,
            Mock.Of<IServerApplicationHost>(),
            configurationManager.Object);
    }

    public void Dispose() => _connection.Dispose();

    [Theory]
    [InlineData(LoginDeviceId)]
    [InlineData(SessionDeviceId)]
    public async Task Save_AuthenticatedDevice_StoresOnTokenDevice(string requestDeviceId)
    {
        var device = await CreateDevice();
        await Authenticate(device, requestDeviceId, AppName);

        await Save(requestDeviceId);

        AssertStored(_deviceManager, true);

        // A new instance reads the values back from the database.
        AssertStored(new DeviceManager(_dbFactory, Mock.Of<IUserManager>()), true);
    }

    [Fact]
    public async Task Save_OtherClientSharingToken_DoesNotStoreOnTokenDevice()
    {
        var device = await CreateDevice();
        await Authenticate(device, SessionDeviceId, "Chromecast");

        await Save(SessionDeviceId);

        AssertStored(_deviceManager, false);
    }

    [Fact]
    public async Task Save_AfterNewLogin_StoresOnNewDevice()
    {
        var oldDevice = await CreateDevice();
        await Authenticate(oldDevice, SessionDeviceId, AppName);
        await _deviceManager.DeleteDevice(oldDevice);

        var newDevice = await CreateDevice();
        await Authenticate(newDevice, SessionDeviceId, AppName);
        await Save(SessionDeviceId);

        AssertStored(_deviceManager, true);
    }

    private static void AssertStored(DeviceManager deviceManager, bool expected)
    {
        var stored = deviceManager.GetStoredCapabilities(LoginDeviceId);
        Assert.NotNull(stored);
        Assert.Equal(expected, stored.Capabilities is not null);
        Assert.Equal(expected, stored.PlaybackDeviceProfile is not null);
    }

    private Task<Device> CreateDevice()
        => _deviceManager.CreateDevice(new Device(_user.Id, AppName, "1.0", "Fire TV", LoginDeviceId));

    private async Task Authenticate(Device device, string deviceId, string client)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization =
            $"MediaBrowser Client=\"{client}\", Device=\"Fire TV\", DeviceId=\"{deviceId}\", Version=\"1.0\", Token=\"{device.AccessToken}\"";

        var info = await _authorizationContext.GetAuthorizationInfo(context.Request);
        Assert.True(info.IsAuthenticated);
        Assert.Equal(deviceId, info.DeviceId);
    }

    private async Task Save(string deviceId)
    {
        _deviceManager.SaveCapabilities(deviceId, new ClientCapabilities());
        await _deviceManager.SavePlaybackDeviceProfile(deviceId, new DeviceProfile { Name = "test" });
    }

    private JellyfinDbContext CreateDbContext()
        => new(
            _dbOptions,
            NullLogger<JellyfinDbContext>.Instance,
            new SqliteDatabaseProvider(null!, NullLogger<SqliteDatabaseProvider>.Instance),
            new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
}
