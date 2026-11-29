using System.Net;

namespace metalTools.ServiceDiscovery.Mdns;

/// <summary>A DNS-SD instance resolved to an address and listening port.</summary>
public sealed record MdnsEndpoint(string Instance, string ServiceType, string Host, IPAddress Address, int Port);

/// <summary>Adapts an installed DNS-SD provider.</summary>
public interface IMdnsBackend
{
    Task<IReadOnlyList<MdnsEndpoint>> BrowseAsync(string serviceType, TimeSpan timeout, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> BrowseTypesAsync(TimeSpan timeout, CancellationToken cancellationToken);
    Task<IAsyncDisposable> AdvertiseAsync(string instance, string serviceType, int port, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Configures local DNS-SD operations and reports provider errors.</summary>
public sealed class MdnsDiscovery
{
    private readonly IMdnsBackend backend;
    private readonly TimeSpan timeout;
    private readonly Action<string>? log;

    private MdnsDiscovery(IMdnsBackend backend, TimeSpan timeout, Action<string>? log)
        => (this.backend, this.timeout, this.log) = (backend, timeout, log);

    /// <summary>Creates a discovery client for the installed platform provider.</summary>
    public static MdnsDiscovery OnLocalNetwork(IMdnsBackend? backend = null)
        => new(backend ?? (OperatingSystem.IsLinux() ? new AvahiBackend() : new BonjourBackend()), TimeSpan.FromSeconds(3), null);

    /// <summary>Sets the maximum provider operation time.</summary>
    public MdnsDiscovery WithTimeout(TimeSpan value)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
        return new(backend, value, log);
    }

    /// <summary>Sets an optional diagnostic callback.</summary>
    public MdnsDiscovery WithLogger(Action<string> logger) => new(backend, timeout, logger);

    /// <summary>Finds resolved instances of the given DNS-SD service type.</summary>
    public Task<IReadOnlyList<MdnsEndpoint>> FindAsync(string serviceType, CancellationToken cancellationToken = default)
    {
        ValidateType(serviceType);
        return RunAsync($"Browse {serviceType}", () => backend.BrowseAsync(serviceType, timeout, cancellationToken));
    }

    /// <summary>Lists service types advertised on the local network.</summary>
    public async Task<IReadOnlyList<string>> BrowseTypesAsync(CancellationToken cancellationToken = default)
        => (await RunAsync("Browse service types", () => backend.BrowseTypesAsync(timeout, cancellationToken)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Advertises an active listener until the returned registration is disposed.</summary>
    public Task<IAsyncDisposable> AdvertiseAsync(string instance, string serviceType, int port, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instance);
        ValidateType(serviceType);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        return RunAsync($"Advertise {instance} ({serviceType}) on {port}",
            () => backend.AdvertiseAsync(instance, serviceType, port, timeout, cancellationToken));
    }

    private static void ValidateType(string serviceType)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (!System.Text.RegularExpressions.Regex.IsMatch(serviceType, @"\A_[A-Za-z0-9-]{1,15}\._(tcp|udp)\z"))
            throw new ArgumentException("Use a DNS-SD type such as _arcpanel._tcp.", nameof(serviceType));
    }

    private async Task<T> RunAsync<T>(string operation, Func<Task<T>> action)
    {
        try
        {
            T result = await action().ConfigureAwait(false);
            log?.Invoke($"{operation} completed");
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"{operation} failed: {ex.Message}");
            throw;
        }
    }
}
