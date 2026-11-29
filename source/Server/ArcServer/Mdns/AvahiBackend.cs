using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace metalTools.ServiceDiscovery.Mdns;

internal sealed class AvahiBackend : IMdnsBackend
{
    public async Task<IReadOnlyList<MdnsEndpoint>> BrowseAsync(string serviceType, TimeSpan timeout, CancellationToken cancellationToken)
        => (await ReadBrowseAsync(timeout, cancellationToken, "-prt", "--", serviceType))
            .Select(Parse).OfType<MdnsEndpoint>().Distinct().ToArray();

    public async Task<IReadOnlyList<string>> BrowseTypesAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => (await ReadBrowseAsync(timeout, cancellationToken, "-apt"))
            .Select(line => line.Split(';'))
            .Where(fields => fields.Length >= 6 && fields[0] == "+" && fields[5] == "local")
            .Select(fields => fields[4]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static async Task<string[]> ReadBrowseAsync(TimeSpan timeout, CancellationToken cancellationToken, params string[] arguments)
    {
        using var deadline = Deadline(timeout, cancellationToken);
        using var process = Start("avahi-browse", arguments);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"avahi-browse exit {process.ExitCode}: {await errors}");
            return (await output).Split('\n');
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Avahi browse did not complete within the configured deadline.");
        }
        finally { Stop(process); }
    }

    public async Task<IAsyncDisposable> AdvertiseAsync(string instance, string serviceType, int port,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(timeout, cancellationToken);
        var process = Start("avahi-publish-service", "--", instance, serviceType, port.ToString(CultureInfo.InvariantCulture));
        try
        {
            while (await process.StandardError.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("Established under name", StringComparison.Ordinal))
                    return new Registration(process);
                if (line.StartsWith("Failed", StringComparison.Ordinal))
                    throw new InvalidOperationException(line);
            }
            throw new InvalidOperationException("avahi-publish-service exited before establishing an announcement.");
        }
        catch (Exception ex)
        {
            Stop(process);
            process.Dispose();
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException("Avahi did not confirm the announcement in time.", ex);
            throw;
        }
    }

    private static MdnsEndpoint? Parse(string line)
    {
        string[] fields = line.Split(';');
        if (fields.Length < 9 || fields[0] != "=" || fields[5] != "local"
            || !IPAddress.TryParse(fields[7], out var address) || !int.TryParse(fields[8], out int port))
            return null;

        // An IPv6 link-local address needs an interface scope to be usable.
        if (address.IsIPv6LinkLocal)
        {
            var adapter = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(item => item.Name == fields[1]);
            int? index = adapter?.GetIPProperties().GetIPv6Properties()?.Index;
            if (index is null) return null;
            address.ScopeId = index.Value;
        }

        var name = Regex.Replace(fields[3], @"\\([0-9]{3})", match =>
            ((char)int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToString());
        // Avahi escapes UTF-8 octets in parsable output.
        if (name != fields[3])
            name = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.Latin1.GetBytes(name));
        return new(name, fields[4], fields[6], address, port);
    }

    private static CancellationTokenSource Deadline(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private static Process Start(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["LC_ALL"] = "C";
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
    }

    private sealed class Registration(Process process) : IAsyncDisposable
    {
        private Process? active = process;

        public ValueTask DisposeAsync()
        {
            var current = Interlocked.Exchange(ref active, null);
            if (current is not null)
            {
                using (current) Stop(current);
            }
            return ValueTask.CompletedTask;
        }
    }
}
