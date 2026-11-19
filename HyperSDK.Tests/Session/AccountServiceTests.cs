using System.Net;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Api;
using HyperSDK.Fakes;
using HyperSDK.Models;
using HyperSDK.Session;
using ReactiveUI.Primitives;
using Xunit;

namespace HyperSDK.Tests.Session;

public sealed class AccountServiceTests
{
    private const string StoredSession = """{"v":1,"user":{"user_id":"old-user","token":"old-token"}}""";
    private const string BasicPath = "/user/info/v1/basic";
    private const string ExpiredResponse = """{"status":3,"msg":"登录已过期，请重新登录","type":"A"}""";
    private const string ValidResponse = """{"status":0,"data":{"hgId":"new-user"}}""";

    private static readonly BootstrapContext Context = new()
    {
        Region = LauncherRegion.China,
        DeviceId = "test-device",
    };

    [Fact]
    public async Task RestoreDiscardsExpiredSessionAndNotifiesOnce()
    {
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(BasicPath, request.RequestUri?.AbsolutePath);
            Assert.Equal("?token=old-token", request.RequestUri?.Query);
            return Task.FromResult(Json(HttpStatusCode.Unauthorized, ExpiredResponse));
        }));
        var store = new FakeTokenStore();
        await store.WriteAsync(StoredSession);
        var api = new LauncherApiClient(http);
        using var account = new AccountService(api, http, store, Context);
        var notices = 0;
        using var subscription = account.SessionExpired.Subscribe(_ => notices++);

        await account.RestoreAsync();
        await account.ValidateSessionAsync();
        await account.RestoreAsync();

        Assert.Null(account.CurrentUser);
        Assert.False(api.IsSignedIn);
        Assert.Null(await store.ReadAsync());
        Assert.Equal(1, notices);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, ExpiredResponse)]
    [InlineData(HttpStatusCode.Unauthorized, """{"status":5}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"status":1,"msg":"invalid parameter"}""")]
    public async Task ValidationKeepsSessionUntilAccountServiceConfirmsExpiry(HttpStatusCode status, string body)
    {
        var expired = false;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(expired
            ? Json(HttpStatusCode.OK, ExpiredResponse)
            : Json(status, body))));
        var store = new FakeTokenStore();
        await store.WriteAsync(StoredSession);
        var api = new LauncherApiClient(http);
        using var account = new AccountService(api, http, store, Context);
        var notices = 0;
        using var subscription = account.SessionExpired.Subscribe(_ => notices++);

        await account.RestoreAsync();

        Assert.Equal("old-user", account.CurrentUser?.UserId);
        Assert.True(api.IsSignedIn);
        Assert.Equal(StoredSession, await store.ReadAsync());
        Assert.Equal(0, notices);

        expired = true;
        await account.ValidateSessionAsync();

        Assert.Null(account.CurrentUser);
        Assert.Null(await store.ReadAsync());
        Assert.Equal(1, notices);
    }

    [Fact]
    public async Task ConcurrentValidationCoalescesAndLateExpiryLeavesNewSessionIntact()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRequests = 0;
        using var http = new HttpClient(new Handler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Post)
                return Json(HttpStatusCode.OK, """{"status":0,"data":{"token":"new-token"}}""");
            if (request.RequestUri?.Query != "?token=old-token")
                return Json(HttpStatusCode.OK, ValidResponse);

            Interlocked.Increment(ref oldRequests);
            started.TrySetResult();
            await finish.Task.WaitAsync(cancellationToken);
            return Json(HttpStatusCode.Unauthorized, ExpiredResponse);
        }));
        var store = new FakeTokenStore();
        await store.WriteAsync(StoredSession);
        var api = new LauncherApiClient(http);
        using var account = new AccountService(api, http, store, Context);
        var notices = 0;
        using var subscription = account.SessionExpired.Subscribe(_ => notices++);

        var restore = account.RestoreAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await account.ValidateSessionAsync();
            await account.SignInWithPasswordAsync("13800000000", "synthetic-password");
        }
        finally
        {
            finish.TrySetResult();
        }
        await restore;

        Assert.Equal(1, oldRequests);
        Assert.Equal("new-user", account.CurrentUser?.UserId);
        Assert.Equal("new-token", api.Session?.Token);
        Assert.Contains("new-token", await store.ReadAsync());
        Assert.Equal(0, notices);

        await account.SignOutAsync();

        Assert.Null(account.CurrentUser);
        Assert.Null(await store.ReadAsync());
        Assert.Equal(0, notices);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class Handler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
