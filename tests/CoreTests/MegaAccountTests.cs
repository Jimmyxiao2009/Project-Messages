using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Yanshuai.Messages.Core;

namespace Yanshuai.Messages.Tests
{
    public static class MegaAccountTests
    {
        private sealed class FakeMegaBrowser : IMegaBrowserLauncher
        {
            public Uri LastUri;
            public bool Result = true;

            public Task<bool> LaunchAsync(Uri authorizationUri)
            {
                LastUri = authorizationUri;
                return Task.FromResult(Result);
            }
        }

        public static void Register()
        {
            Runner.Add("Mega OAuth", "PKCE S256 匹配 RFC 7636 向量", delegate
            {
                const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
                const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
                Check.Equal(challenge, MegaOAuthPkce.CreateChallenge(verifier), "S256 challenge");
            });

            Runner.Add("Mega OAuth", "授权地址只请求最小 scope 且强制 S256", delegate
            {
                var uri = MegaOAuthPkce.BuildAuthorizationUri(
                    "https://mega.test/api/v2/oauth/authorize",
                    "client-1",
                    MegaAccountOptions.DefaultRedirectUri,
                    "state-1",
                    "challenge-1",
                    MegaOAuthPkce.DefaultScopes);
                Check.Contains(uri, "code_challenge_method=S256", "强制 S256");
                Check.Contains(uri, "scope=profile.read%20offline_access", "最小 scope");
                Check.False(uri.Contains("social.read"), "不申请社交读权限");
                Check.False(uri.Contains("dm"), "不申请 DM 权限");
                Check.False(uri.Contains("activity"), "不申请活动权限");
            });

            Runner.Add("Mega OAuth", "回调校验 state、重复参数与精确 redirect", delegate
            {
                var ok = MegaOAuthPkce.ParseCallback(
                    new Uri("megamessages://oauth/callback?code=abc&state=state-1"),
                    "state-1", MegaAccountOptions.DefaultRedirectUri);
                Check.True(ok.Success && ok.Code == "abc", "合法回调");

                var wrongState = MegaOAuthPkce.ParseCallback(
                    new Uri("megamessages://oauth/callback?code=abc&state=wrong"),
                    "state-1", MegaAccountOptions.DefaultRedirectUri);
                Check.False(wrongState.Success && wrongState.Error == "state_mismatch", "state 不匹配");

                var duplicate = MegaOAuthPkce.ParseCallback(
                    new Uri("megamessages://oauth/callback?code=abc&code=def&state=state-1"),
                    "state-1", MegaAccountOptions.DefaultRedirectUri);
                Check.False(duplicate.Success && duplicate.Error == "invalid_response", "重复参数拒绝");

                var wrongRedirect = MegaOAuthPkce.ParseCallback(
                    new Uri("megamessages://oauth/other?code=abc&state=state-1"),
                    "state-1", MegaAccountOptions.DefaultRedirectUri);
                Check.False(wrongRedirect.Success && wrongRedirect.Error == "invalid_redirect", "回调路径必须精确匹配");
            });

            Runner.Add("Mega OAuth", "服务地址拒绝非 HTTPS 与凭据 URL", delegate
            {
                var options = new MegaAccountOptions { BaseUrl = "http://mega.test", ClientId = "client-1" };
                bool rejected = false;
                try { options.Validate(); } catch (ArgumentException) { rejected = true; }
                Check.True(rejected, "公网 HTTP 拒绝");

                options.BaseUrl = "https://user:pass@mega.test";
                rejected = false;
                try { options.Validate(); } catch (ArgumentException) { rejected = true; }
                Check.True(rejected, "URL 凭据拒绝");
            });

            Runner.Add("Mega OAuth", "授权码交换后令牌进入安全存储且清除 pending", delegate
            {
                var secrets = new InMemorySecretStore();
                var http = new FakeHttpTransport();
                var browser = new FakeMegaBrowser();
                var client = new MegaAccountClient(
                    new MegaAccountOptions { BaseUrl = "https://mega.test", ClientId = "client-1" },
                    http, secrets, browser);

                client.LaunchAuthorizationAsync(CancellationToken.None).Wait();
                Check.True(browser.LastUri != null, "系统浏览器已启动");
                Check.True(secrets.Get(MegaAccountClient.PendingKey).Length > 0, "pending 已保存");
                Check.True(secrets.Get(MegaAccountClient.TokenKey).Length == 0, "授权前没有令牌");

                var state = JObject.Parse(secrets.Get(MegaAccountClient.PendingKey))["State"].ToString();
                http.NextBody = "{\"access_token\":\"access-1\",\"token_type\":\"Bearer\",\"expires_in\":300," +
                                "\"refresh_token\":\"refresh-1\",\"scope\":\"profile.read offline_access\",\"consent_id\":\"consent-1\"}";
                var tokens = client.CompleteAuthorizationAsync(
                    new Uri("megamessages://oauth/callback?code=code-1&state=" + Uri.EscapeDataString(state)),
                    CancellationToken.None).Result;

                Check.Equal("access-1", tokens.AccessToken, "access token");
                Check.True(client.HasTokensAsync().Result, "令牌已保存");
                Check.True(secrets.Get(MegaAccountClient.PendingKey).Length == 0, "pending 已清除");
                var body = JObject.Parse(http.Requests[0].Body);
                Check.Equal("code-1", body["code"].ToString(), "授权码");
                Check.True(body["code_verifier"].ToString().Length >= 43, "PKCE verifier");
            });

            Runner.Add("Mega OAuth", "错误 state 不换令牌并清除 pending", delegate
            {
                var secrets = new InMemorySecretStore();
                var http = new FakeHttpTransport();
                var client = new MegaAccountClient(
                    new MegaAccountOptions { BaseUrl = "https://mega.test", ClientId = "client-1" },
                    http, secrets, new FakeMegaBrowser());
                client.LaunchAuthorizationAsync(CancellationToken.None).Wait();

                bool rejected = false;
                try
                {
                    client.CompleteAuthorizationAsync(
                        new Uri("megamessages://oauth/callback?code=code-1&state=wrong"),
                        CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (MegaAccountException exception) { rejected = exception.Code == "state_mismatch"; }
                Check.True(rejected, "错误 state 拒绝");
                Check.EqualInt(0, http.Requests.Count, "不发令牌请求");
                Check.True(secrets.Get(MegaAccountClient.PendingKey).Length == 0, "pending 已清除");
            });

            Runner.Add("Mega OAuth", "撤销清除本机令牌并发送 refresh token", delegate
            {
                var secrets = new InMemorySecretStore();
                secrets.Set(MegaAccountClient.TokenKey, "{\"BaseUrl\":\"https://mega.test\",\"ClientId\":\"client-1\"," +
                    "\"AccessToken\":\"access-1\",\"RefreshToken\":\"refresh-1\",\"ExpiresAtUtc\":\"2099-01-01T00:00:00+00:00\"}");
                var http = new FakeHttpTransport { NextStatus = 204, NextBody = "" };
                var client = new MegaAccountClient(
                    new MegaAccountOptions { BaseUrl = "https://mega.test", ClientId = "client-1" },
                    http, secrets, new FakeMegaBrowser());

                client.RevokeAsync(CancellationToken.None).Wait();
                Check.True(secrets.Get(MegaAccountClient.TokenKey).Length == 0, "本机令牌已清除");
                var body = JObject.Parse(http.Requests[0].Body);
                Check.Equal("refresh-1", body["token"].ToString(), "撤销 refresh token");
                Check.Equal("refresh_token", body["token_type_hint"].ToString(), "token hint");
            });

            Runner.Add("Mega 隐私", "系统分享只产生固定非敏感状态文本", delegate
            {
                Check.Equal("言枢 Messages · Mega 集成已开启", MegaSharePayload.CreateStatusText(), "固定分享文本");
            });

            Runner.Add("Mega 隐私", "旧设置修复后 Mega 配置存在且默认关闭", delegate
            {
                var settings = new GlobalSettings { Mega = null };
                settings.Repair();
                Check.True(settings.Mega != null, "Mega 配置已修复");
                Check.False(settings.Mega.Enabled, "默认关闭");
            });

            Runner.Add("Mega 隐私", "设置序列化不包含 OAuth 令牌", delegate
            {
                var settings = new GlobalSettings();
                settings.Mega.BaseUrl = "https://mega.test";
                settings.Mega.ClientId = "client-1";
                settings.Mega.Enabled = true;
                var json = Newtonsoft.Json.JsonConvert.SerializeObject(settings);
                Check.False(json.Contains("access_token"), "不写 access token");
                Check.False(json.Contains("refresh_token"), "不写 refresh token");
                Check.False(json.Contains("code_verifier"), "不写 PKCE verifier");
            });

            Runner.Add("Mega OAuth", "默认使用正式入口并自动迁移旧测试地址与已保存令牌", delegate
            {
                var defaults = new MegaAccountOptions();
                Check.Equal("https://api.mobilecore.win", defaults.BaseUrl, "默认正式 API 地址");
                Check.Equal("https://api.mobilecore.win", MegaAccountOptions.NormalizeBaseUrl("https://103.236.91.136:6680/"), "迁移旧测试端口地址");

                var secrets = new InMemorySecretStore();
                secrets.Set(MegaAccountClient.TokenKey, "{\"BaseUrl\":\"https://103.236.91.136:6680\",\"ClientId\":\"client-1\"," +
                    "\"AccessToken\":\"access-legacy\",\"RefreshToken\":\"refresh-legacy\",\"ExpiresAtUtc\":\"2099-01-01T00:00:00+00:00\"}");
                var http = new FakeHttpTransport { NextStatus = 200, NextBody = "{\"subject\":\"u1\",\"app_id\":\"client-1\",\"consent_id\":\"c1\",\"scope\":\"profile.read\"}" };
                var client = new MegaAccountClient(new MegaAccountOptions { ClientId = "client-1" }, http, secrets, new FakeMegaBrowser());

                var user = client.GetUserInfoAsync(CancellationToken.None).GetAwaiter().GetResult();
                Check.Equal("u1", user.Subject, "保留旧用户会话读取信息");
                Check.True(http.Requests[0].Url.StartsWith("https://api.mobilecore.win/api/v2/oauth/userinfo", StringComparison.Ordinal), "迁移后请求正式 userinfo");
                var persisted = JObject.Parse(secrets.Get(MegaAccountClient.TokenKey));
                Check.Equal("https://api.mobilecore.win", persisted["BaseUrl"].ToString(), "已保存令牌 BaseUrl 已更新");
            });
        }
    }
}
