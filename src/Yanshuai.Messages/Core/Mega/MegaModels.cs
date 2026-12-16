using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Yanshuai.Messages.Core
{
    /// <summary>Mega 集成的非敏感配置。令牌不进入这里，也不进工作区备份。</summary>
    public sealed class MegaSettings
    {
        [JsonProperty("enabled")] public bool Enabled { get; set; }
        [JsonProperty("baseUrl")] public string BaseUrl { get; set; } = MegaAccountOptions.ProductionBaseUrl;
        [JsonProperty("clientId")] public string ClientId { get; set; } = "";
    }

    public sealed class MegaAccountOptions
    {
        public const string ProductionBaseUrl = "https://api.mobilecore.win";
        public const string LegacyTestBaseUrl = "https://103.236.91.136:6680";
        public const string DefaultRedirectUri = "megamessages://oauth/callback";

        public string BaseUrl { get; set; } = ProductionBaseUrl;
        public string ClientId { get; set; } = "";
        public string RedirectUri { get; set; } = DefaultRedirectUri;

        public string AuthorizationEndpoint { get { return Endpoint("authorize"); } }
        public string TokenEndpoint { get { return Endpoint("token"); } }
        public string RevokeEndpoint { get { return Endpoint("revoke"); } }
        public string UserInfoEndpoint { get { return Endpoint("userinfo"); } }

        public static bool IsLegacyBaseUrl(string address)
        {
            var trimmed = (address ?? string.Empty).Trim().TrimEnd('/');
            Uri uri;
            if (string.IsNullOrEmpty(trimmed) || !Uri.TryCreate(trimmed, UriKind.Absolute, out uri))
                return false;
            return string.Equals(uri.Host, "103.236.91.136", StringComparison.OrdinalIgnoreCase) && uri.Port == 6680;
        }

        public static string NormalizeBaseUrl(string address)
        {
            var trimmed = (address ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed) || IsLegacyBaseUrl(trimmed))
                return ProductionBaseUrl;
            return trimmed;
        }

        public void Validate()
        {
            BaseUrl = NormalizeBaseUrl(BaseUrl);
            Uri uri;
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host) ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                !(string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                  (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)))
                throw new ArgumentException("Mega 服务地址必须是 HTTPS 地址；仅本机调试允许 HTTP。");

            if (string.IsNullOrWhiteSpace(ClientId) || ClientId.Length > 128)
                throw new ArgumentException("请填写已登记的 Mega 公共客户端 ID。");
            foreach (var character in ClientId)
                if (char.IsWhiteSpace(character) || char.IsControl(character))
                    throw new ArgumentException("Mega 客户端 ID 含有空白或控制字符。");

            if (!string.Equals(RedirectUri, DefaultRedirectUri, StringComparison.Ordinal))
                throw new ArgumentException("Mega 授权回调地址不匹配。");
        }

        private string Endpoint(string name)
        {
            return (BaseUrl ?? "").TrimEnd('/') + "/api/v2/oauth/" + name;
        }
    }

    public sealed class MegaTokenSet
    {
        public string BaseUrl { get; set; }
        public string ClientId { get; set; }
        public string AccessToken { get; set; }
        public string TokenType { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public string RefreshToken { get; set; }
        public string Scope { get; set; }
        public string ConsentId { get; set; }
    }

    public sealed class MegaUserInfo
    {
        [JsonProperty("subject")] public string Subject { get; set; }
        [JsonProperty("app_id")] public string AppId { get; set; }
        [JsonProperty("consent_id")] public string ConsentId { get; set; }
        [JsonProperty("scope")] public string Scope { get; set; }
    }

    public sealed class MegaOAuthCallbackResult
    {
        public bool Success { get; private set; }
        public string Code { get; private set; }
        public string Error { get; private set; }

        private MegaOAuthCallbackResult(bool success, string code, string error)
        {
            Success = success;
            Code = code;
            Error = error;
        }

        public static MegaOAuthCallbackResult Succeed(string code)
        {
            return new MegaOAuthCallbackResult(true, code, null);
        }

        public static MegaOAuthCallbackResult Fail(string error)
        {
            return new MegaOAuthCallbackResult(false, null, error);
        }
    }

    public interface IMegaBrowserLauncher
    {
        Task<bool> LaunchAsync(Uri authorizationUri);
    }

    public sealed class MegaPendingAuthorization
    {
        public string State { get; set; }
        public string Verifier { get; set; }
        public string BaseUrl { get; set; }
        public string ClientId { get; set; }
        public string RedirectUri { get; set; }
    }

    public sealed class MegaTokenResponse
    {
        [JsonProperty("access_token")] public string AccessToken { get; set; }
        [JsonProperty("token_type")] public string TokenType { get; set; }
        [JsonProperty("expires_in")] public int ExpiresIn { get; set; }
        [JsonProperty("refresh_token")] public string RefreshToken { get; set; }
        [JsonProperty("scope")] public string Scope { get; set; }
        [JsonProperty("consent_id")] public string ConsentId { get; set; }

        public MegaTokenSet ToTokenSet(MegaAccountOptions options)
        {
            return new MegaTokenSet
            {
                BaseUrl = options.BaseUrl,
                ClientId = options.ClientId,
                AccessToken = AccessToken,
                TokenType = TokenType,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(ExpiresIn > 0 ? ExpiresIn : 300),
                RefreshToken = RefreshToken,
                Scope = Scope,
                ConsentId = ConsentId
            };
        }
    }

    public sealed class MegaTokenPayload
    {
        public string BaseUrl { get; set; }
        public string ClientId { get; set; }
        public string AccessToken { get; set; }
        public string TokenType { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
        public string RefreshToken { get; set; }
        public string Scope { get; set; }
        public string ConsentId { get; set; }

        public static MegaTokenPayload FromTokenSet(MegaTokenSet tokens)
        {
            return new MegaTokenPayload
            {
                BaseUrl = tokens.BaseUrl,
                ClientId = tokens.ClientId,
                AccessToken = tokens.AccessToken,
                TokenType = tokens.TokenType,
                ExpiresAtUtc = tokens.ExpiresAtUtc,
                RefreshToken = tokens.RefreshToken,
                Scope = tokens.Scope,
                ConsentId = tokens.ConsentId
            };
        }

        public MegaTokenSet ToTokenSet()
        {
            return new MegaTokenSet
            {
                BaseUrl = BaseUrl,
                ClientId = ClientId,
                AccessToken = AccessToken,
                TokenType = TokenType,
                ExpiresAtUtc = ExpiresAtUtc,
                RefreshToken = RefreshToken,
                Scope = Scope,
                ConsentId = ConsentId
            };
        }
    }

    public sealed class MegaAccountException : Exception
    {
        public MegaAccountException(string code, string message) : base(message)
        {
            Code = code;
        }

        public string Code { get; private set; }
    }

    /// <summary>系统分享只允许这个固定文本，绝不接收会话、提示词、附件或角色数据。</summary>
    public static class MegaSharePayload
    {
        public const string StatusText = "言枢 Messages · Mega 集成已开启";

        public static string CreateStatusText()
        {
            return StatusText;
        }
    }
}
