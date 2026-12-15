using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Scm4287.Integration.Tests;

[CollectionDefinition("Retail integration", DisableParallelization = true)]
public sealed class RetailIntegrationCollection : ICollectionFixture<RetailIntegrationFixture>
{
}

public sealed class RetailIntegrationFixture : IAsyncLifetime
{
    private readonly string _projectName = $"scm4287-test-{Guid.NewGuid():N}";
    private readonly string _jwtSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    private string _repositoryRoot = string.Empty;
    private int _ordersPort;
    private int _inventoryPort;
    private bool _composeStarted;

    public HttpClient Client { get; private set; } = null!;

    public string RepositoryRoot => _repositoryRoot;

    public Uri BaseAddress => new($"http://127.0.0.1:{_ordersPort}/");

    public Uri InventoryAddress => new($"http://127.0.0.1:{_inventoryPort}");

    public Uri WebSocketAddress => new UriBuilder(BaseAddress) { Scheme = "ws", Path = "ws" }.Uri;

    public string AdminToken => CreateToken("admin");

    public string UserToken => CreateToken("user");

    public async Task InitializeAsync()
    {
        _repositoryRoot = FindRepositoryRoot(AppContext.BaseDirectory);
        _ordersPort = GetAvailablePort();
        do
        {
            _inventoryPort = GetAvailablePort();
        }
        while (_inventoryPort == _ordersPort);
        Client = new HttpClient
        {
            BaseAddress = BaseAddress,
            Timeout = TimeSpan.FromSeconds(30)
        };

        var ready = false;
        try
        {
            _composeStarted = true;
            await RunDockerComposeAsync("up", "--detach", "--build");
            await WaitUntilReadyAsync();
            ready = true;
        }
        finally
        {
            if (!ready && _composeStarted)
            {
                await RunDockerComposeAsync("down");
                _composeStarted = false;
            }
        }
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        if (_composeStarted)
        {
            await RunDockerComposeAsync("down");
            _composeStarted = false;
        }
    }

    public HttpRequestMessage CreateRequest(HttpMethod method, string path, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string? token,
        object? body = null)
    {
        using var request = CreateRequest(method, path, token, body);
        return await Client.SendAsync(request);
    }

    internal async Task<AvailabilityDto> GetAvailabilityAsync(string resourceId = "4287-R1")
    {
        using var response = await SendAsync(HttpMethod.Get, $"availability/{resourceId}", AdminToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AvailabilityDto>()
            ?? throw new InvalidOperationException("Availability response was empty.");
    }

    public async Task ResetAsync()
    {
        using var response = await SendAsync(HttpMethod.Post, "api/reset", AdminToken);
        if (response.StatusCode != HttpStatusCode.NoContent)
        {
            var detail = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Inventory reset failed: {(int)response.StatusCode} {detail}");
        }
    }

    public Task PauseInventoryAsync() => RunDockerComposeAsync("pause", "inventory");

    public Task UnpauseInventoryAsync() => RunDockerComposeAsync("unpause", "inventory");

    public string CreateToken(
        string role,
        string? issuer = null,
        string? audience = null,
        DateTimeOffset? expiresAt = null,
        DateTimeOffset? issuedAt = null,
        string? signingSecret = null)
    {
        var issued = issuedAt ?? DateTimeOffset.UtcNow;
        var expires = expiresAt ?? issued.AddMinutes(15);
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer ?? "scm-4287",
            aud = audience ?? "scm-4287",
            sub = role,
            role,
            iat = issued.ToUnixTimeSeconds(),
            nbf = issued.ToUnixTimeSeconds(),
            exp = expires.ToUnixTimeSeconds()
        }));
        var signingInput = $"{header}.{payload}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret ?? _jwtSecret));
        var signature = Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{signature}";
    }

    private async Task WaitUntilReadyAsync()
    {
        var lastFailure = "no response";
        for (var attempt = 0; attempt < 90; attempt++)
        {
            try
            {
                var stock = await GetAvailabilityAsync();
                if (stock.ResourceId == "4287-R1" && stock.Remaining == 4307)
                {
                    return;
                }

                lastFailure = $"unexpected stock response: {stock}";
            }
            catch (HttpRequestException exception)
            {
                lastFailure = exception.Message;
            }
            catch (TaskCanceledException exception)
            {
                lastFailure = exception.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new InvalidOperationException($"OrderService and InventoryService did not become ready: {lastFailure}");
    }

    private async Task<string> RunDockerComposeAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FindDockerCli(),
            WorkingDirectory = _repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("compose");
        startInfo.ArgumentList.Add("--project-name");
        startInfo.ArgumentList.Add(_projectName);
        startInfo.ArgumentList.Add("--project-directory");
        startInfo.ArgumentList.Add(_repositoryRoot);
        startInfo.ArgumentList.Add("--file");
        startInfo.ArgumentList.Add(Path.Combine(_repositoryRoot, "docker-compose.yml"));
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["JWT_SECRET"] = _jwtSecret;
        startInfo.Environment["ORDERS_PORT"] = _ordersPort.ToString();
        startInfo.Environment["INVENTORY_PORT"] = _inventoryPort.ToString();

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the Docker CLI.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await standardOutput;
        var error = await standardError;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"docker compose {string.Join(' ', arguments)} failed with exit code {process.ExitCode}.{Environment.NewLine}{output}{error}");
        }

        return output + error;
    }

    private static string FindDockerCli()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[]
        {
            Path.Combine(localAppData, "Programs", "DockerDesktop", "resources", "bin", "docker.exe"),
            Path.Combine(programFiles, "Docker", "Docker", "resources", "bin", "docker.exe")
        };

        return candidates.FirstOrDefault(File.Exists) ?? "docker";
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepositoryRoot(string startPath)
    {
        for (var directory = new DirectoryInfo(startPath); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "docker-compose.yml")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository root containing docker-compose.yml.");
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed record AvailabilityDto(string ResourceId, int Remaining);

internal sealed record OrderDto(string Id, string ResourceId, int Quantity, string Status);
