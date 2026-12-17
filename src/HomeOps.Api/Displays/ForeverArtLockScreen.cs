using System.Security.Cryptography;
using System.Text.Json;

namespace HomeOps.Api.Displays;

internal sealed record LockScreenStatus(bool Enabled, int? LatestAvailableGeneration = null,
    int? LastAppliedGeneration = null, DateTimeOffset? LastUpdateUtc = null, string? LastError = null)
{
    public string Mechanism => "Windows.System.UserProfile.LockScreen.SetImageFileAsync";
}

internal sealed class ForeverArtLockScreen : BackgroundService
{
    private sealed record Head(string Id, int? Sequence, string WorldId, string Status, string Hash);
    private sealed record Publication(Head? Head);
    private sealed record Applied(string Id, int Generation, DateTimeOffset Updated, int Slot);

    private readonly string directory;
    private readonly Func<string, CancellationToken, Task> apply;
    private volatile LockScreenStatus status;
    private Applied? last;
    private bool pendingSave;
    public LockScreenStatus Status => status;

    public ForeverArtLockScreen(IConfiguration configuration)
        : this(bool.TryParse(configuration["Operations:ForeverArtLockScreen:Enabled"], out var enabled) && enabled,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HomeOps", "ForeverArt"),
            WindowsLockScreen.ApplyAsync) { }

    internal ForeverArtLockScreen(bool enabled, string directory, Func<string, CancellationToken, Task> apply)
    {
        status = new(enabled);
        this.directory = directory;
        this.apply = apply;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        do
        {
            await PollAsync(client, stoppingToken);
            if (!status.Enabled) return;
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        } while (!stoppingToken.IsCancellationRequested);
    }

    internal async Task PollAsync(HttpClient client, CancellationToken token)
    {
        const string api = "http://127.0.0.1:54140/api/";
        var state = Path.Combine(directory, "applied.json");
        try
        {
            if (last is null && File.Exists(state))
            {
                try
                {
                    last = JsonSerializer.Deserialize<Applied>(await File.ReadAllTextAsync(state, token));
                }
                catch (JsonException)
                {
                    // A damaged checkpoint is replaced only after a successful Windows update.
                    last = null;
                }
                status = status with { LastAppliedGeneration = last?.Generation, LastUpdateUtc = last?.Updated };
            }
            if (!status.Enabled) return;
            if (pendingSave) await SaveAsync(state, token);

            var json = await client.GetByteArrayAsync(api + "status", token);
            var head = JsonSerializer.Deserialize<Publication>(json, JsonSerializerOptions.Web)?.Head;
            if (head is not { WorldId: "forever-art", Status: "success", Sequence: >= 0 } ||
                !Guid.TryParseExact(head.Id, "N", out _))
                throw new InvalidDataException("No successful Forever Art head.");
            status = status with { LatestAvailableGeneration = head.Sequence };
            if (last?.Id != head.Id)
            {
                var png = await client.GetByteArrayAsync(api + "image/" + head.Id, token);
                if (!png.AsSpan().StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]) ||
                    !Convert.ToHexString(SHA256.HashData(png)).Equals(head.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid Forever Art PNG or checksum.");

                Directory.CreateDirectory(directory);
                var slot = last?.Slot == 1 ? 0 : 1;
                var path = Path.Combine(directory, $"art-{slot}.png");
                await File.WriteAllBytesAsync(path, png, token);
                await apply(path, token);
                last = new(head.Id, head.Sequence.Value, DateTimeOffset.UtcNow, slot);
                status = status with { LastAppliedGeneration = last.Generation, LastUpdateUtc = last.Updated };
                pendingSave = true;
                await SaveAsync(state, token);
            }
            status = status with { LastError = null };
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            status = status with { LastError = ex.Message };
        }
    }

    private async Task SaveAsync(string state, CancellationToken token)
    {
        await File.WriteAllTextAsync(state + ".tmp", JsonSerializer.Serialize(last), token);
        File.Move(state + ".tmp", state, true);
        pendingSave = false;
    }
}
