using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Yanshuai.Messages.Core
{
    public static class MegaOAuthPkce
    {
        public static readonly string[] DefaultScopes = { "profile.read", "offline_access" };

        public static string NewVerifier()
        {
            return Base64Url(RandomBytes(32));
        }

        public static string NewState()
        {
            return Base64Url(RandomBytes(32));
        }

        public static string CreateChallenge(string verifier)
        {
            if (!IsValidVerifier(verifier)) throw new ArgumentException("PKCE verifier 无效。", "verifier");
            using (var sha = SHA256.Create())
                return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        }

        public static bool IsValidVerifier(string verifier)
        {
            if (verifier == null || verifier.Length < 43 || verifier.Length > 128) return false;
            foreach (var character in verifier)
            {
                if (!((character >= 'A' && character <= 'Z') ||
                      (character >= 'a' && character <= 'z') ||
                      (character >= '0' && character <= '9') ||
                      character == '-' || character == '.' || character == '_' || character == '~'))
                    return false;
            }
            return true;
        }

        public static string BuildAuthorizationUri(
            string authorizationEndpoint,
            string clientId,
            string redirectUri,
            string state,
            string codeChallenge,
            IEnumerable<string> scopes)
        {
            if (string.IsNullOrWhiteSpace(authorizationEndpoint) || string.IsNullOrWhiteSpace(clientId) ||
                string.IsNullOrWhiteSpace(redirectUri) || string.IsNullOrWhiteSpace(state) ||
                string.IsNullOrWhiteSpace(codeChallenge))
                throw new ArgumentException("OAuth 授权参数不完整。");

            var scopeList = new List<string>(scopes ?? new string[0]);
            scopeList.RemoveAll(string.IsNullOrWhiteSpace);
            if (scopeList.Count == 0) throw new ArgumentException("至少需要一个 OAuth scope。", "scopes");

            var query = new List<string>
            {
                "response_type=code",
                "client_id=" + Uri.EscapeDataString(clientId),
                "redirect_uri=" + Uri.EscapeDataString(redirectUri),
                "state=" + Uri.EscapeDataString(state),
                "code_challenge=" + Uri.EscapeDataString(codeChallenge),
                "code_challenge_method=S256",
                "scope=" + Uri.EscapeDataString(string.Join(" ", scopeList.ToArray()))
            };
            return authorizationEndpoint + (authorizationEndpoint.IndexOf('?') >= 0 ? "&" : "?") +
                   string.Join("&", query.ToArray());
        }

        public static MegaOAuthCallbackResult ParseCallback(Uri callback, string expectedState, string expectedRedirectUri)
        {
            if (callback == null) throw new ArgumentNullException("callback");
            if (string.IsNullOrEmpty(expectedState)) throw new ArgumentException("缺少 state。", "expectedState");
            if (!SameRedirect(callback, expectedRedirectUri)) return MegaOAuthCallbackResult.Fail("invalid_redirect");

            var values = ParseQuery(callback.Query);
            if (values.ContainsKey("duplicate_parameter")) return MegaOAuthCallbackResult.Fail("invalid_response");

            string state;
            if (!values.TryGetValue("state", out state) ||
                !string.Equals(state, expectedState, StringComparison.Ordinal))
                return MegaOAuthCallbackResult.Fail("state_mismatch");

            string error;
            if (values.TryGetValue("error", out error)) return MegaOAuthCallbackResult.Fail(error);

            string code;
            if (!values.TryGetValue("code", out code) || string.IsNullOrEmpty(code))
                return MegaOAuthCallbackResult.Fail("invalid_response");

            return MegaOAuthCallbackResult.Succeed(code);
        }

        private static bool SameRedirect(Uri callback, string expectedRedirectUri)
        {
            Uri expected;
            if (!Uri.TryCreate(expectedRedirectUri, UriKind.Absolute, out expected)) return false;
            return string.Equals(callback.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(callback.Host, expected.Host, StringComparison.OrdinalIgnoreCase) &&
                   callback.Port == expected.Port &&
                   string.Equals(callback.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal) &&
                   callback.UserInfo.Length == 0 && callback.Fragment.Length == 0;
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query)) return result;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                if (string.IsNullOrEmpty(part)) continue;
                int separator = part.IndexOf('=');
                string rawKey = separator < 0 ? part : part.Substring(0, separator);
                string rawValue = separator < 0 ? "" : part.Substring(separator + 1);
                string key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                string value = Uri.UnescapeDataString(rawValue.Replace('+', ' '));
                if (result.ContainsKey(key))
                {
                    result["duplicate_parameter"] = key;
                    return result;
                }
                result[key] = value;
            }
            return result;
        }

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(bytes);
            return bytes;
        }

        private static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }
}
