using System.Net;
using System.Text;
using AiRaccoon.Settings;
using AiRaccoon.Setup.Cli.Commands;
using AiRaccoon.Sharing;
using Shouldly;
using Xunit;

namespace AiRaccoon.Tests.Unit.Setup;

[Trait(TestCategories.Category, TestCategories.Unit)]
[Trait(TestCategories.Speed, TestCategories.Fast)]
public sealed class ServerSettingsStoreCandidateRefusalTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "access-denied", ErrorCode.Usage.RequestRejected)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "model-migration-in-progress", ErrorCode.Server.MigrationRefused)]
    public async Task List_PreservesKnownServerRefusal(HttpStatusCode statusCode, string kind, int expectedErrorCode)
    {
        using var client = Client(statusCode, kind);
        var store = new ServerSettingsStore(client, "token", TimeSpan.FromSeconds(1));

        var refusal = await Should.ThrowAsync<SharingRefusedException>(() =>
            store.ListAsync("project", 10, false, false, TestContext.Current.CancellationToken));

        refusal.Kind.ShouldBe(kind);
        CliFailureErrorCode.For(refusal).ShouldBe(expectedErrorCode);
    }

    [Fact]
    public async Task List_UnauthorizedKeepsTheCredentialRefusal()
    {
        using var client = Client(HttpStatusCode.Unauthorized, "credential-refused");
        var store = new ServerSettingsStore(client, "token", TimeSpan.FromSeconds(1));

        await Should.ThrowAsync<SettingsServerRefusedException>(() =>
            store.ListAsync("project", 10, false, false, TestContext.Current.CancellationToken));
    }

    private static HttpClient Client(HttpStatusCode statusCode, string kind)
    {
        var body = $$"""{"title":"Refused","status":{{(int)statusCode}},"detail":"Request refused","kind":"{{kind}}"}""";
        return new HttpClient(new FixedResponseHandler(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json")
        }))
        {
            BaseAddress = new Uri("https://settings.example/")
        };
    }

    private sealed class FixedResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response);
    }
}
