using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScenarioOnDrive.Core.Storage;

namespace ScenarioOnDrive.Core.Drive
{
    public interface ITokenProtector
    {
        byte[] Protect(byte[] plainBytes);
        byte[] Unprotect(byte[] protectedBytes);
    }

    public sealed class GoogleOAuthClient
    {
        public const string DriveReadOnlyScope = "https://www.googleapis.com/auth/drive.readonly";

        private readonly OAuthClientCredentials _credentials;
        private readonly string _tokenFilePath;
        private readonly ITokenProtector _protector;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);

        private StoredOAuthToken _cachedToken;

        public GoogleOAuthClient(
            OAuthClientCredentials credentials,
            string tokenFilePath,
            ITokenProtector protector,
            HttpClient httpClient = null)
        {
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _tokenFilePath = tokenFilePath ?? throw new ArgumentNullException(nameof(tokenFilePath));
            _protector = protector ?? throw new ArgumentNullException(nameof(protector));
            _http = httpClient ?? new HttpClient();
        }

        public static OAuthClientCredentials LoadCredentialsFromFile(string credentialsJsonPath)
        {
            if (string.IsNullOrWhiteSpace(credentialsJsonPath) || !File.Exists(credentialsJsonPath))
            {
                throw new FileNotFoundException("Google OAuth credentials.json not found.", credentialsJsonPath);
            }
            string json = File.ReadAllText(credentialsJsonPath, Encoding.UTF8);
            OAuthClientCredentialsWrapper wrapper = JsonFileStore.Deserialize<OAuthClientCredentialsWrapper>(json);
            OAuthClientCredentials creds = wrapper?.Installed ?? wrapper?.Web;
            if (creds == null || string.IsNullOrWhiteSpace(creds.ClientId))
            {
                throw new InvalidDataException("Invalid credentials.json: missing installed/web client_id.");
            }
            return creds;
        }

        public static string CreateCodeVerifier()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Base64UrlEncode(bytes);
        }

        public static string CreateCodeChallengeS256(string verifier)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(verifier));
                return Base64UrlEncode(hash);
            }
        }

        public bool HasSavedToken()
        {
            if (_cachedToken != null) return !string.IsNullOrEmpty(_cachedToken.RefreshToken);
            if (!File.Exists(_tokenFilePath)) return false;
            try
            {
                StoredOAuthToken loaded = LoadToken();
                return loaded != null && !string.IsNullOrEmpty(loaded.RefreshToken);
            }
            catch
            {
                return false;
            }
        }

        public void SignOut()
        {
            _cachedToken = null;
            if (File.Exists(_tokenFilePath))
            {
                File.Delete(_tokenFilePath);
            }
        }

        public string BuildAuthorizationUrl(string redirectUri, string state, string codeChallenge, bool forceConsent)
        {
            string baseUri = string.IsNullOrWhiteSpace(_credentials.AuthUri)
                ? "https://accounts.google.com/o/oauth2/v2/auth"
                : _credentials.AuthUri;

            var query = new StringBuilder();
            query.Append("client_id=").Append(Uri.EscapeDataString(_credentials.ClientId));
            query.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
            query.Append("&response_type=code");
            query.Append("&scope=").Append(Uri.EscapeDataString(DriveReadOnlyScope));
            query.Append("&access_type=offline");
            query.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge));
            query.Append("&code_challenge_method=S256");
            query.Append("&state=").Append(Uri.EscapeDataString(state));
            if (forceConsent)
            {
                query.Append("&prompt=consent");
            }

            return baseUri + (baseUri.Contains("?") ? "&" : "?") + query;
        }

        public async Task<StoredOAuthToken> AuthorizeInteractiveAsync(
            Action<string> openBrowser = null,
            bool forceConsent = false,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            int port = GetAvailableLoopbackPort();
            string redirectUri = $"http://127.0.0.1:{port}/";
            string state = CreateCodeVerifier().Substring(0, 16);
            string verifier = CreateCodeVerifier();
            string challenge = CreateCodeChallengeS256(verifier);
            bool needConsent = forceConsent || !HasSavedToken();
            string authUrl = BuildAuthorizationUrl(redirectUri, state, challenge, needConsent);

            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add(redirectUri);
                listener.Start();

                if (openBrowser != null)
                {
                    openBrowser(authUrl);
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = authUrl,
                        UseShellExecute = true
                    });
                }

                Task<HttpListenerContext> contextTask = listener.GetContextAsync();
                using (cancellationToken.Register(() => { try { listener.Stop(); } catch { } }))
                {
                    HttpListenerContext ctx = await contextTask.ConfigureAwait(false);
                    string error = ctx.Request.QueryString["error"];
                    string receivedState = ctx.Request.QueryString["state"];
                    string code = ctx.Request.QueryString["code"];

                    string html = string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(code) && string.Equals(state, receivedState, StringComparison.Ordinal)
                        ? "<html><meta charset='utf-8'><body><h2>認証が完了しました</h2><p>このタブを閉じて ScenarioOnDrive に戻ってください。</p></body></html>"
                        : "<html><meta charset='utf-8'><body><h2>認証に失敗しました</h2><p>アプリ画面のエラーを確認してください。</p></body></html>";

                    byte[] body = Encoding.UTF8.GetBytes(html);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length, cancellationToken).ConfigureAwait(false);
                    ctx.Response.Close();

                    if (!string.IsNullOrEmpty(error))
                    {
                        throw new OAuthReauthRequiredException("OAuth authorization was denied or failed: " + error);
                    }
                    if (!string.Equals(state, receivedState, StringComparison.Ordinal))
                    {
                        throw new OAuthReauthRequiredException("OAuth state mismatch.");
                    }
                    if (string.IsNullOrEmpty(code))
                    {
                        throw new OAuthReauthRequiredException("OAuth authorization code missing.");
                    }

                    StoredOAuthToken token = await ExchangeCodeAsync(code, redirectUri, verifier, cancellationToken).ConfigureAwait(false);
                    SaveToken(token);
                    _cachedToken = token;
                    return token;
                }
            }
        }

        public async Task<StoredOAuthToken> ExchangeCodeAsync(
            string code,
            string redirectUri,
            string codeVerifier,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var fields = new Dictionary<string, string>
            {
                { "code", code },
                { "client_id", _credentials.ClientId },
                { "redirect_uri", redirectUri },
                { "grant_type", "authorization_code" },
                { "code_verifier", codeVerifier }
            };
            if (!string.IsNullOrEmpty(_credentials.ClientSecret))
            {
                fields["client_secret"] = _credentials.ClientSecret;
            }

            OAuthTokenResponse resp = await PostTokenAsync(fields, cancellationToken).ConfigureAwait(false);
            return new StoredOAuthToken
            {
                AccessToken = resp.AccessToken,
                RefreshToken = resp.RefreshToken,
                Scope = resp.Scope,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, resp.ExpiresInSeconds - 60)).ToString("o")
            };
        }

        public async Task<string> GetValidAccessTokenAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_cachedToken == null)
                {
                    _cachedToken = LoadToken();
                }
                if (_cachedToken == null)
                {
                    throw new OAuthReauthRequiredException("No saved OAuth token found. Please sign in.");
                }

                DateTimeOffset expiresAt;
                if (!string.IsNullOrEmpty(_cachedToken.AccessToken) &&
                    DateTimeOffset.TryParse(_cachedToken.ExpiresAtUtc, out expiresAt) &&
                    expiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
                {
                    return _cachedToken.AccessToken;
                }

                if (string.IsNullOrEmpty(_cachedToken.RefreshToken))
                {
                    throw new OAuthReauthRequiredException("Refresh token missing. Please sign in again.");
                }

                var fields = new Dictionary<string, string>
                {
                    { "refresh_token", _cachedToken.RefreshToken },
                    { "client_id", _credentials.ClientId },
                    { "grant_type", "refresh_token" }
                };
                if (!string.IsNullOrEmpty(_credentials.ClientSecret))
                {
                    fields["client_secret"] = _credentials.ClientSecret;
                }

                OAuthTokenResponse resp = await PostTokenAsync(fields, cancellationToken).ConfigureAwait(false);
                _cachedToken.AccessToken = resp.AccessToken;
                if (!string.IsNullOrEmpty(resp.RefreshToken))
                {
                    _cachedToken.RefreshToken = resp.RefreshToken;
                }
                if (!string.IsNullOrEmpty(resp.Scope))
                {
                    _cachedToken.Scope = resp.Scope;
                }
                _cachedToken.ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, resp.ExpiresInSeconds - 60)).ToString("o");
                SaveToken(_cachedToken);
                return _cachedToken.AccessToken;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private async Task<OAuthTokenResponse> PostTokenAsync(Dictionary<string, string> fields, CancellationToken cancellationToken)
        {
            string tokenUri = string.IsNullOrWhiteSpace(_credentials.TokenUri)
                ? "https://oauth2.googleapis.com/token"
                : _credentials.TokenUri;

            using (var content = new FormUrlEncodedContent(fields))
            using (HttpResponseMessage response = await _http.PostAsync(tokenUri, content, cancellationToken).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                OAuthTokenResponse parsed = null;
                try
                {
                    parsed = JsonFileStore.Deserialize<OAuthTokenResponse>(body);
                }
                catch { }

                if (!response.IsSuccessStatusCode)
                {
                    string errCode = parsed?.Error ?? string.Empty;
                    string errDesc = parsed?.ErrorDescription ?? body;
                    if (string.Equals(errCode, "invalid_grant", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new OAuthReauthRequiredException(
                            "OAuth refresh token expired or revoked (invalid_grant). Please sign in again. Details: " + errDesc);
                    }
                    throw new DriveApiException((int)response.StatusCode, errCode, "OAuth token request failed: " + errDesc);
                }

                if (parsed == null || string.IsNullOrEmpty(parsed.AccessToken))
                {
                    throw new DriveApiException((int)response.StatusCode, "empty_token", "OAuth token endpoint returned no access_token.");
                }
                return parsed;
            }
        }

        public void SaveToken(StoredOAuthToken token)
        {
            string dir = Path.GetDirectoryName(_tokenFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonFileStore.Serialize(token);
            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] protectedBytes = _protector.Protect(plain);
            string temp = _tokenFilePath + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp, protectedBytes);
            try
            {
                if (File.Exists(_tokenFilePath)) File.Delete(_tokenFilePath);
                File.Move(temp, _tokenFilePath);
            }
            catch
            {
                if (File.Exists(temp)) try { File.Delete(temp); } catch { }
                throw;
            }
            _cachedToken = token;
        }

        public StoredOAuthToken LoadToken()
        {
            if (!File.Exists(_tokenFilePath))
            {
                return null;
            }
            byte[] protectedBytes = File.ReadAllBytes(_tokenFilePath);
            byte[] plain = _protector.Unprotect(protectedBytes);
            string json = Encoding.UTF8.GetString(plain);
            return JsonFileStore.Deserialize<StoredOAuthToken>(json);
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static int GetAvailableLoopbackPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
