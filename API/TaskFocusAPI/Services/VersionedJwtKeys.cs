using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.IdentityModel.Tokens;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace TaskFocusAPI.Services;

internal sealed class VersionedJwtKeys(IConfiguration configuration, TimeProvider clock, ILogger<VersionedJwtKeys> logger) : BackgroundService
{
    internal const string Algorithm = SecurityAlgorithms.HmacSha256;
    private readonly KeySpec[] _specs = ReadSpecs(configuration.GetSection("SessionValidation"));
    private volatile KeyEntry[]? _keys;

    internal bool IsAvailable => _keys is not null;

    internal void WarmUp() => TryLoad(TimeSpan.FromSeconds(5), CancellationToken.None);

    internal string Issue(IEnumerable<Claim> claims, DateTimeOffset? expires = null)
    {
        var now = clock.GetUtcNow();
        return WriteToken(_keys![0].Key, claims, now, expires ?? now.AddHours(24));
    }

    internal IEnumerable<SecurityKey> Resolve(string? id) => _keys?
        .Where(entry => entry.Key.KeyId == id && (entry.RetiresUtc is null || clock.GetUtcNow() < entry.RetiresUtc))
        .Select(entry => entry.Key) ?? [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!IsAvailable)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            if (TryLoad(TimeSpan.FromSeconds(15), stoppingToken, retry: true))
                logger.LogWarning("The JWT signing key set is now available.");
        }
    }

    private bool TryLoad(TimeSpan timeout, CancellationToken stoppingToken, bool retry = false)
    {
        try
        {
            using var deadline = new CancellationTokenSource(timeout, clock);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
            _keys = _specs.Select(spec => ReadKey(spec, cancellation.Token)).ToArray();
            return true;
        }
        catch (Exception error) when (retry || IsLoadFailure(error))
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (IsLoadFailure(error)) logger.LogError(error, "Could not prepare the JWT signing key set.");
            else logger.LogError("Could not prepare the JWT signing key set ({FailureType}).", error.GetType().Name);
            return false;
        }
    }

    private static bool IsLoadFailure(Exception error) => error is RequestFailedException or AuthenticationFailedException
        or InvalidOperationException or SecurityTokenException or HttpRequestException or IOException
        or TimeoutException or OperationCanceledException
        || error is AggregateException aggregate && aggregate.Flatten().InnerExceptions.All(IsLoadFailure);

    private KeyEntry ReadKey(KeySpec spec, CancellationToken cancellationToken)
    {
        var secret = configuration[$"SessionValidation:KeyMaterial:{spec.Version}"]
            ?? ReadVaultVersion(spec.Version, cancellationToken);
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (bytes.Length < 32) throw new InvalidOperationException("Signing key material must be at least 32 UTF-8 bytes.");

        var key = new SymmetricSecurityKey(bytes) { KeyId = spec.Id };
        var now = clock.GetUtcNow();
        new JwtSecurityTokenHandler().ValidateToken(WriteToken(key, [], now, now.AddMinutes(1)), new TokenValidationParameters
        {
            IssuerSigningKey = key,
            ValidateIssuerSigningKey = true,
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            ValidAlgorithms = [Algorithm]
        }, out _);
        return new KeyEntry(key, spec.RetiresUtc);
    }

    private string ReadVaultVersion(string version, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(configuration["AzureKeyVaultUrl"], UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("An HTTPS Vault URL is required for the configured signing key version.");

        return new SecretClient(url, new DefaultAzureCredential())
            .GetSecret("JwtSecurityKey", version, cancellationToken: cancellationToken).Value.Value;
    }

    private static KeySpec[] ReadSpecs(IConfiguration section)
    {
        var activeId = section["ActiveKeyId"];
        var keys = section.GetSection("Keys").GetChildren().Select(entry =>
        {
            var version = entry["Version"];
            if (!ValidIdentifier(entry.Key) || version is null || !ValidIdentifier(version))
                throw new InvalidOperationException("Each signing key requires a key ID and a pinned version.");

            DateTimeOffset? retiresUtc = null;
            if (entry["RetiresUtc"] is string cutoff)
            {
                if (entry.Key == activeId || !DateTimeOffset.TryParseExact(cutoff, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed) || parsed.Offset != TimeSpan.Zero)
                    throw new InvalidOperationException("Only an accepted verifier can have a UTC retirement time.");
                retiresUtc = parsed;
            }

            return new KeySpec(entry.Key, version, retiresUtc);
        }).OrderByDescending(key => key.Id == activeId).ToArray();

        if (keys.Length is < 1 or > 2 || keys[0].Id != activeId ||
            keys.Select(key => key.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Length ||
            keys.Select(key => key.Version).Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Length)
            throw new InvalidOperationException("Configure one active signing key and at most one other version.");

        return keys;
    }

    private static bool ValidIdentifier(string value) => value.Length is > 0 and <= 128 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string WriteToken(SecurityKey key, IEnumerable<Claim> claims,
        DateTimeOffset issued, DateTimeOffset expires) => new JwtSecurityTokenHandler().WriteToken(
        new JwtSecurityToken(claims: claims, notBefore: issued.UtcDateTime, expires: expires.UtcDateTime,
            signingCredentials: new SigningCredentials(key, Algorithm)));

    private sealed record KeyEntry(SymmetricSecurityKey Key, DateTimeOffset? RetiresUtc);
    private sealed record KeySpec(string Id, string Version, DateTimeOffset? RetiresUtc);
}
