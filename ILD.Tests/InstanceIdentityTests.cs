using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

public class InstanceIdentityTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("ild-identity-").FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    [Fact]
    public void The_id_is_made_once_and_belongs_to_the_data_folder()
    {
        var folder = Path.Combine(_data, "not-there-yet");

        var first = InstanceIdentity.LoadId(folder);

        Assert.Equal(first, InstanceIdentity.LoadId(folder));
        Assert.NotEqual(first, InstanceIdentity.LoadId(Path.Combine(_data, "other")));
        Assert.Equal([InstanceIdentity.FileName], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void A_damaged_id_is_never_replaced()
    {
        var file = Path.Combine(_data, InstanceIdentity.FileName);
        File.WriteAllText(file, "");

        Assert.Contains(file, Assert.Throws<InvalidOperationException>(() => InstanceIdentity.LoadId(_data)).Message);
        Assert.Equal("", File.ReadAllText(file));
    }

    [Fact]
    public void An_id_that_cannot_be_stored_stops_the_start()
    {
        var file = Path.Combine(_data, "a-file");
        File.WriteAllText(file, "");

        Assert.Contains("does not start", Assert.Throws<InvalidOperationException>(() => InstanceIdentity.LoadId(file)).Message);
    }

    [Fact]
    public async Task The_name_is_the_environments_then_the_stored_one_then_the_users()
    {
        using var db = new TestDb();
        using var sp = new ServiceCollection().AddSingleton<IAppSettingStore>(db.Settings).BuildServiceProvider();
        InstanceIdentity With(string? environment)
            => new(Guid.NewGuid(), environment, null, "tester", sp.GetRequiredService<IServiceScopeFactory>());

        Assert.Equal("tester's ILD", With("").Name);

        await db.Settings.UpsertAsync(AppSettingKeys.InstanceName, " Laptop ", TestContext.Current.CancellationToken);
        var stored = With(null);
        await stored.RefreshNameAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Laptop", stored.Name);

        var fixedName = With("Gaming PC");
        await fixedName.RefreshNameAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("Gaming PC", true), (fixedName.Name, fixedName.NameIsFromEnvironment));
    }

    [Fact]
    public async Task Every_call_to_the_server_says_who_makes_it()
    {
        var id = Guid.NewGuid();
        var identity = new InstanceIdentity(id, "Büro", "https://ild.example.com", "tester", null!);
        var handler = new Capture();
        var client = new WorkItemServerClient(new HttpClient(handler), null!, identity);

        await client.GetChangesAsync(new WorkItemServerOptions { BaseUrl = "http://server.test", ApiKey = "k" }, 7, TestContext.Current.CancellationToken);

        var header = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(handler.Header!))).RootElement;
        Assert.Equal((id.ToString(), "Büro", "https://ild.example.com"),
            (header.GetProperty("id").GetString(), header.GetProperty("name").GetString(), header.GetProperty("url").GetString()));
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Header { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Header = request.Headers.GetValues("X-ILD-Instance").Single();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
