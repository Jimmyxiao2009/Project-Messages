using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Yanshuai.Messages.Core
{
    /// <summary>
    /// Messages 的最小 Mega 公共客户端。只申请 profile.read 与 offline_access；
    /// 不接触 Social/DM/Activity，也不接受任何会话、提示词、附件或角色数据。
    /// </summary>
    public sealed class MegaAccountClient
    {
        public const string PendingKey = "mega.oauth.pending";
        public const string TokenKey = "mega.oauth.tokens";

        private readonly MegaAccountOptions _options;
        private readonly IHttpTransport _http;
        private readonly ISecretStore _secrets;
        private readonly IMegaBrowserLauncher _browser;

        public MegaAccountClient(
            MegaAccountOptions options,
            IHttpTransport http,
            ISecretStore secrets,
            IMegaBrowserLauncher browser)
        {
            if (options == null) throw new ArgumentNullException("options");
            _options = options;
            _http = http ?? throw new ArgumentNullException("http");
            _secrets = secrets ?? throw new ArgumentNullException("secrets");
            _browser = browser ?? throw new ArgumentNullException("browser");
        }

        public async Task LaunchAuthorizationAsync(CancellationToken ct)
        {
            _options.Validate();
            var state = MegaOAuthPkce.NewState();
            var verifier = MegaOAuthPkce.NewVerifier();
            var challenge = MegaOAuthPkce.CreateChallenge(verifier);
            var uri = MegaOAuthPkce.BuildAuthorizationUri(
                _options.AuthorizationEndpoint,
                _options.ClientId,
                _options.RedirectUri,
                state,
                challenge,
                MegaOAuthPkce.DefaultScopes);

            _secrets.Set(PendingKey, JsonConvert.SerializeObject(new MegaPendingAuthorization
            {
                State = state,
                Verifier = verifier,
                BaseUrl = _options.BaseUrl,
                ClientId = _options.ClientId,
                RedirectUri = _options.RedirectUri
            }));

            bool launched;
            try
            {
                launched = await _browser.LaunchAsync(new Uri(uri)).ConfigureAwait(false);
            }
            catch
            {
                _secrets.Remove(PendingKey);
                throw;
            }

            if (!launched)
            {
                _secrets.Remove(PendingKey);
                throw new MegaAccountException("browser_launch_failed", "无法打开系统浏览器。");
            }
        }

        public async Task<MegaTokenSet> CompleteAuthorizationAsync(Uri callback, CancellationToken ct)
        {
            var pending = LoadPending();
            if (pending == null) throw new MegaAccountException("no_pending_authorization", "没有待完成的 Mega 授权。");

            try
            {
                var result = MegaOAuthPkce.ParseCallback(callback, pending.State, pending.RedirectUri);
                if (!result.Success)
                    throw new MegaAccountException(result.Error, "Mega 授权回调未通过校验。");

                var options = new MegaAccountOptions
                {
                    BaseUrl = pending.BaseUrl,
                    ClientId = pending.ClientId,
                    RedirectUri = pending.RedirectUri
                };
                options.Validate();

                var response = await PostJsonAsync(options.TokenEndpoint, new
                {
                    grant_type = "authorization_code",
                    code = result.Code,
                    redirect_uri = pending.RedirectUri,
                    code_verifier = pending.Verifier,
                    client_id = pending.ClientId
                }, ct).ConfigureAwait(false);

                var tokenResponse = JsonConvert.DeserializeObject<MegaTokenResponse>(response);
                if (tokenResponse == null)
                    throw new MegaAccountException("invalid_token_response", "Mega 令牌响应为空。");
                var tokens = tokenResponse.ToTokenSet(options);
                if (string.IsNullOrEmpty(tokens.AccessToken))
                    throw new MegaAccountException("invalid_token_response", "Mega 令牌响应缺少 access token。");
                await SaveTokensAsync(tokens).ConfigureAwait(false);
                return tokens;
            }
            finally
            {
                _secrets.Remove(PendingKey);
            }
        }

        public async Task<MegaTokenSet> RefreshAsync(CancellationToken ct)
        {
            var current = await LoadTokensAsync().ConfigureAwait(false);
            if (current == null || string.IsNullOrEmpty(current.RefreshToken))
                throw new MegaAccountException("no_refresh_token", "没有可用的 Mega refresh token。");

            var options = new MegaAccountOptions { BaseUrl = current.BaseUrl, ClientId = current.ClientId };
            options.Validate();
            var response = await PostJsonAsync(options.TokenEndpoint, new
            {
                grant_type = "refresh_token",
                refresh_token = current.RefreshToken,
                client_id = current.ClientId
            }, ct).ConfigureAwait(false);

            var tokenResponse = JsonConvert.DeserializeObject<MegaTokenResponse>(response);
            if (tokenResponse == null)
                throw new MegaAccountException("invalid_token_response", "Mega 刷新响应为空。");
            var refreshed = tokenResponse.ToTokenSet(options);
            if (string.IsNullOrEmpty(refreshed.AccessToken))
                throw new MegaAccountException("invalid_token_response", "Mega 刷新响应缺少 access token。");
            if (string.IsNullOrEmpty(refreshed.RefreshToken)) refreshed.RefreshToken = current.RefreshToken;
            await SaveTokensAsync(refreshed).ConfigureAwait(false);
            return refreshed;
        }

        public async Task RevokeAsync(CancellationToken ct)
        {
            var current = await LoadTokensAsync().ConfigureAwait(false);
            try
            {
                if (current == null) return;
                var options = new MegaAccountOptions { BaseUrl = current.BaseUrl, ClientId = current.ClientId };
                options.Validate();
                var token = string.IsNullOrEmpty(current.RefreshToken) ? current.AccessToken : current.RefreshToken;
                await PostJsonAsync(options.RevokeEndpoint, new
                {
                    token,
                    client_id = current.ClientId,
                    token_type_hint = string.IsNullOrEmpty(current.RefreshToken) ? "access_token" : "refresh_token"
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                _secrets.Remove(TokenKey);
                _secrets.Remove(PendingKey);
            }
        }

        public async Task<MegaUserInfo> GetUserInfoAsync(CancellationToken ct)
        {
            var tokens = await LoadTokensAsync().ConfigureAwait(false);
            if (tokens == null || string.IsNullOrEmpty(tokens.AccessToken))
                throw new MegaAccountException("not_authenticated", "尚未连接 Mega 账号。");

            if (tokens.ExpiresAtUtc != DateTimeOffset.MinValue && tokens.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                tokens = await RefreshAsync(ct).ConfigureAwait(false);

            var options = new MegaAccountOptions { BaseUrl = tokens.BaseUrl, ClientId = tokens.ClientId };
            options.Validate();
            var request = new HttpRequestSpec
            {
                Method = HttpMethodKind.Get,
                Url = options.UserInfoEndpoint,
                TimeoutSeconds = 30,
                MaxResponseBytes = 1024 * 1024
            };
            request.Headers["Authorization"] = "Bearer " + tokens.AccessToken;
            request.Headers["Accept"] = "application/json";
            var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            EnsureSuccess(response);
            var user = JsonConvert.DeserializeObject<MegaUserInfo>(response.Body);
            if (user == null) throw new MegaAccountException("invalid_userinfo_response", "Mega 账号信息响应为空。");
            return user;
        }

        public async Task<bool> HasTokensAsync()
        {
            var tokens = await LoadTokensAsync().ConfigureAwait(false);
            return tokens != null && !string.IsNullOrEmpty(tokens.AccessToken);
        }

        public async Task ClearLocalAsync()
        {
            _secrets.Remove(TokenKey);
            _secrets.Remove(PendingKey);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        private async Task<string> PostJsonAsync(string url, object body, CancellationToken ct)
        {
            var request = new HttpRequestSpec
            {
                Method = HttpMethodKind.Post,
                Url = url,
                Body = JsonConvert.SerializeObject(body),
                TimeoutSeconds = 30,
                MaxResponseBytes = 1024 * 1024
            };
            request.Headers["Accept"] = "application/json";
            var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            EnsureSuccess(response);
            return response.Body;
        }

        private static void EnsureSuccess(HttpResponseSpec response)
        {
            if (response == null || !response.IsSuccess)
            {
                int status = response != null ? response.StatusCode : 0;
                throw new MegaAccountException("oauth_http_error", "Mega 服务请求失败（HTTP " + status + "）。");
            }
        }

        private MegaPendingAuthorization LoadPending()
        {
            var json = _secrets.Get(PendingKey);
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonConvert.DeserializeObject<MegaPendingAuthorization>(json); }
            catch { return null; }
        }

        private Task<MegaTokenSet> LoadTokensAsync()
        {
            var json = _secrets.Get(TokenKey);
            if (string.IsNullOrEmpty(json)) return Task.FromResult<MegaTokenSet>(null);
            try
            {
                var payload = JsonConvert.DeserializeObject<MegaTokenPayload>(json);
                var tokens = payload == null ? null : payload.ToTokenSet();
                if (tokens != null && MegaAccountOptions.IsLegacyBaseUrl(tokens.BaseUrl))
                {
                    tokens.BaseUrl = MegaAccountOptions.ProductionBaseUrl;
                    _secrets.Set(TokenKey, JsonConvert.SerializeObject(MegaTokenPayload.FromTokenSet(tokens)));
                }
                return Task.FromResult(tokens);
            }
            catch
            {
                return Task.FromResult<MegaTokenSet>(null);
            }
        }

        private Task SaveTokensAsync(MegaTokenSet tokens)
        {
            _secrets.Set(TokenKey, JsonConvert.SerializeObject(MegaTokenPayload.FromTokenSet(tokens)));
            return Task.CompletedTask;
        }
    }
}
