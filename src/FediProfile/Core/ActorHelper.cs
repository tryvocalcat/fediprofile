using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using FediProfile.Models;

namespace FediProfile.Core;

public class ActorHelper
{
    private readonly string _privatePem;
    private readonly string _keyId;
    private readonly ILogger? _logger;

    public ActorHelper(string privatePem, string keyId, ILogger? logger = null)
    {
        _privatePem = privatePem;
        _keyId = keyId;
        _logger = logger;
    }

    public async Task<ActivityPubActor?> FetchActorInformationAsync(string actorUrl)
    {
        _logger?.LogInformation("Fetching actor information from {ActorUrl}", actorUrl);

        try
        {
            var jsonContent = await SendGetSignedRequest(new Uri(actorUrl));

            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };

            var actor = JsonSerializer.Deserialize<ActivityPubActor>(jsonContent, options);
            _logger?.LogInformation("Successfully fetched actor: {ActorId}", actor?.Id);
            return actor;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error fetching actor information from {ActorUrl}", actorUrl);
            return null;
        }
    }

    public async Task<string> SendGetSignedRequest(Uri url)
    {
        _logger?.LogInformation("Sending signed GET request to {Url}", url);

        string date = DateTime.UtcNow.ToString("r");

        using (RSA rsa = RSA.Create())
        {
            rsa.ImportFromPem(_privatePem);

            string signedString = $"(request-target): get {url.AbsolutePath}\nhost: {url.Host}\ndate: {date}";

            byte[] signatureBytes = rsa.SignData(Encoding.UTF8.GetBytes(signedString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string signature = Convert.ToBase64String(signatureBytes);

            Console.WriteLine(_keyId);
            Console.WriteLine(signature);

            string header = $"keyId=\"{_keyId}\",headers=\"(request-target) host date\",signature=\"{signature}\",algorithm=\"rsa-sha256\"";

            using (HttpClient client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }))
            {
                client.DefaultRequestHeaders.Add("Host", url.Host);
                client.DefaultRequestHeaders.Add("Date", date);
                client.DefaultRequestHeaders.Add("Signature", header);
                client.DefaultRequestHeaders.Add("Accept", "application/activity+json, application/ld+json, application/json");

                var response = await client.GetAsync(url);

                _logger?.LogInformation("GET {Url} - {StatusCode}", url, response.StatusCode);

                response.EnsureSuccessStatusCode();

                return await response.Content.ReadAsStringAsync();
            }
        }
    }

    private static string CreateHashSha256(string input)
    {
        using (SHA256 sha256 = SHA256.Create())
        {
            byte[] hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToBase64String(hashBytes);
        }
    }

    public async Task<string> SendPostSignedRequest(string document, Uri url, bool ensureSuccess = false, CancellationToken cancellationToken = default)
    {
        _logger?.LogInformation($"Sending POST request to {url}");

        string date = DateTime.UtcNow.ToString("r");

        using (RSA rsa = RSA.Create())
        {
            rsa.ImportFromPem(_privatePem);

            string digest = $"SHA-256={CreateHashSha256(document)}";
            var host = ensureSuccess ? url.Authority : url.Host;
            var path = ensureSuccess ? url.PathAndQuery : url.AbsolutePath;
            string signedString = $"(request-target): post {path}\nhost: {host}\ndate: {date}\ndigest: {digest}";

            byte[] signatureBytes = rsa.SignData(Encoding.UTF8.GetBytes(signedString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string signature = Convert.ToBase64String(signatureBytes);

            string header = $"keyId=\"{_keyId}\",headers=\"(request-target) host date digest\",signature=\"{signature}\",algorithm=\"rsa-sha256\"";

            using (HttpClient client = ensureSuccess ? new HttpClient(CreatePublicInboxHandler()) : new HttpClient())
            {
                if (ensureSuccess)
                    client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Add("Host", host);
                client.DefaultRequestHeaders.Add("Date", date);
                client.DefaultRequestHeaders.Add("Signature", header);
                client.DefaultRequestHeaders.Add("Digest", digest);

                _logger?.LogInformation($"Document: {document}");

                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(document, Encoding.UTF8, "application/activity+json")
                };
                using var response = await client.SendAsync(request,
                    ensureSuccess ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                    cancellationToken);
                _logger?.LogInformation($"POST {url} - {response.StatusCode}");

                if (ensureSuccess)
                {
                    response.EnsureSuccessStatusCode();
                    return string.Empty;
                }

                return await response.Content.ReadAsStringAsync(cancellationToken);
            }
        }
    }

    internal static SocketsHttpHandler CreatePublicInboxHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
            SocketException? lastError = null;
            foreach (var address in addresses.Where(IsPublicAddress))
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex)
                {
                    socket.Dispose();
                    lastError = ex;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw new HttpRequestException("Inbox has no reachable public address.", lastError);
        }
    };

    private static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (bytes[0] & 0xe0) == 0x20 &&
                   !(bytes[0] == 0x20 && bytes[1] == 0x01 &&
                     ((bytes[2] == 0x0d && bytes[3] == 0xb8) || (bytes[2] == 0 && bytes[3] == 0))) &&
                   !(bytes[0] == 0x20 && bytes[1] == 0x02);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        return bytes[0] != 0 && bytes[0] != 10 && bytes[0] != 127 && bytes[0] < 224 &&
               !(bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) &&
               !(bytes[0] == 169 && bytes[1] == 254) &&
               !(bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) &&
               !(bytes[0] == 192 && bytes[1] == 168) &&
               !(bytes[0] == 192 && bytes[1] == 0 && (bytes[2] == 0 || bytes[2] == 2)) &&
               !(bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19 || (bytes[1] == 51 && bytes[2] == 100))) &&
               !(bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);
    }
}
