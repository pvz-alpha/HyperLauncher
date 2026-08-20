using System.Net;
using System.Text;
using HyperSDK.Abstractions;
using HyperSDK.Models;
using HyperSDK.Session;
using Xunit;

namespace HyperSDK.Tests.Session;

public sealed class AccountApiClientTests
{
    private static readonly BootstrapContext Context = new()
    {
        Region = LauncherRegion.China,
        DeviceId = "test-device",
    };

    [Fact]
    public async Task PasswordLoginLoadsBasicUserAfterTokenResponse()
    {
        var handler = new RoutingHandler((request, _) =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("token_by_phone_password", StringComparison.Ordinal) == true)
            {
                return Json("{\"status\":0,\"data\":{\"token\":\"token-only\",\"deviceToken\":\"device\"}}");
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("token-only", request.RequestUri?.Query["?token=".Length..]);
            return Json("{\"data\":{\"hgId\":\"user-42\",\"phone\":\"186****0000\",\"email\":\"user@example.invalid\",\"identityNum\":\"id****0000\",\"identityName\":\"张**\",\"nickName\":null,\"isMinor\":false,\"isLatestUserAgreement\":true},\"msg\":\"OK\",\"status\":0,\"type\":\"A\"}");
        });

        var client = new AccountApiClient(new HttpClient(handler), Context);
        var user = await client.SignInWithPasswordAsync("13800138000", "password", CancellationToken.None);

        Assert.Equal("user-42", user.UserId);
        Assert.Equal("token-only", user.Token);
        Assert.Equal("device", user.DeviceToken);
        Assert.Equal("186****0000", user.Phone);
        Assert.Equal("id****0000", user.IdentityNum);
        Assert.Equal("张**", user.IdentityName);
        Assert.False(user.IsMinor);
        Assert.Equal("user@example.invalid", user.Email);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task PhoneCodeLoginAcceptsFlatTokenAndNestedBasicResponse()
    {
        var handler = new RoutingHandler((request, _) => request.RequestUri?.AbsolutePath.EndsWith("token_by_phone_code", StringComparison.Ordinal) == true
            ? Json("{\"status\":0,\"token\":\"code-token\",\"hgId\":\"legacy-id\"}")
            : Json("{\"status\":0,\"data\":{\"hgId\":\"user-43\",\"nickName\":\"Test User\",\"isMinor\":false,\"isLatestUserAgreement\":true}}"));

        var client = new AccountApiClient(new HttpClient(handler), Context);
        var user = await client.SignInWithPhoneCodeAsync("13800138000", "000000", CancellationToken.None);

        Assert.Equal("user-43", user.UserId);
        Assert.Equal("code-token", user.Token);
        Assert.Equal("Test User", user.NickName);
    }

    [Fact]
    public async Task Http200PasswordFailureIsReportedAsAuthenticationError()
    {
        var handler = new RoutingHandler((_, _) => Json("{\"msg\":\"登录失败，账号或密码错误\",\"status\":100,\"type\":\"C1\"}"));
        var client = new AccountApiClient(new HttpClient(handler), Context);

        var exception = await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            client.SignInWithPasswordAsync("13800138000", "wrong", CancellationToken.None));

        Assert.Equal(100, exception.Status);
        Assert.Contains("账号或密码错误", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Http200PhoneCodeFailureIsReportedAsAuthenticationError()
    {
        var handler = new RoutingHandler((_, _) => Json("{\"msg\":\"登录失败，手机号码或验证码错误\",\"status\":101,\"type\":\"C1\"}"));
        var client = new AccountApiClient(new HttpClient(handler), Context);

        var exception = await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            client.SignInWithPhoneCodeAsync("13800138000", "wrong", CancellationToken.None));

        Assert.Equal(101, exception.Status);
        Assert.Contains("验证码错误", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CaptchaChallengeIsReportedBeforeBasicRequest()
    {
        var handler = new RoutingHandler((_, _) => Json("{\"status\":0,\"data\":{\"captcha\":{\"new_captcha\":true}}}"));
        var client = new AccountApiClient(new HttpClient(handler), Context);

        var exception = await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            client.SignInWithPhoneCodeAsync("13800138000", "000000", CancellationToken.None));

        Assert.True(exception.RequiresSecurityVerification);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MissingBasicUserIdIsNotReportedAsPasswordFailure()
    {
        var handler = new RoutingHandler((request, _) => request.RequestUri?.AbsolutePath.Contains("token_by_phone_password", StringComparison.Ordinal) == true
            ? Json("{\"status\":0,\"data\":{\"token\":\"valid-token\"}}")
            : Json("{\"status\":0,\"msg\":\"OK\",\"type\":\"A\"}"));
        var client = new AccountApiClient(new HttpClient(handler), Context);

        var exception = await Assert.ThrowsAsync<AccountAuthenticationException>(() =>
            client.SignInWithPasswordAsync("13800138000", "password", CancellationToken.None));

        Assert.Contains("用户 ID", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("密码错误", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class RoutingHandler(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = route(request, cancellationToken);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
