using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace metalTools.ServiceDiscovery.Mdns;

internal sealed class BonjourBackend : IMdnsBackend
{
    private const uint Add = 2;
    private const ushort Ptr = 12;
    private const ushort Internet = 1;

    public async Task<IReadOnlyList<MdnsEndpoint>> BrowseAsync(string serviceType, TimeSpan timeout, CancellationToken cancellationToken)
        => (await Task.Run(() => Browse(serviceType, timeout, cancellationToken), cancellationToken)).Distinct().ToArray();

    public async Task<IReadOnlyList<string>> BrowseTypesAsync(TimeSpan timeout, CancellationToken cancellationToken)
        => await Task.Run(() => BrowseTypes(timeout, cancellationToken), cancellationToken);

    private static string[] BrowseTypes(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int error = 0;
        RecordReply callback = (_, flags, _, status, _, _, _, length, data, _, _) =>
        {
            if (status != 0) { error = status; return; }
            if ((flags & Add) == 0) return;
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, length);
            if (bytes.Length < 3 || bytes[0] > 63 || bytes[0] + 2 >= bytes.Length) return;
            int next = 1 + bytes[0];
            if (bytes[next] != 4 || next + 5 >= bytes.Length) return;
            types.Add(Encoding.ASCII.GetString(bytes, 1, bytes[0]) + "." + Encoding.ASCII.GetString(bytes, next + 1, 4));
        };
        Check(QueryRecord(out var reference, 0, 0, "_services._dns-sd._udp.local.", Ptr, Internet, callback, 0));
        using var operation = new Operation(reference, callback);
        operation.Pump(timeout, () => error != 0, cancellationToken);
        Check(error);
        return types.ToArray();
    }

    private static MdnsEndpoint[] Browse(string type, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var instances = new HashSet<(uint Index, string Name, string Type, string Domain)>();
        int error = 0;
        BrowseReply callback = (_, flags, index, status, name, service, domain, _) =>
        {
            if (status != 0) { error = status; return; }
            var item = (index, name, service, domain);
            if ((flags & Add) != 0) instances.Add(item);
            else instances.Remove(item);
        };
        Check(StartBrowse(out var reference, 0, 0, type, "local.", callback, 0));
        using var operation = new Operation(reference, callback);
        var slice = TimeSpan.FromTicks(timeout.Ticks / 2);
        operation.Pump(slice, () => error != 0, cancellationToken);
        Check(error);

        return Task.WhenAll(instances.Select(instance => ResolveAsync(instance, slice, cancellationToken)))
            .GetAwaiter().GetResult().SelectMany(item => item).ToArray();
    }

    private static async Task<MdnsEndpoint[]> ResolveAsync(
        (uint Index, string Name, string Type, string Domain) instance, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        string? host = null;
        int port = 0, error = 0;
        ResolveReply callback = (_, _, _, status, _, target, networkPort, _, _, _) =>
        {
            error = status;
            if (status != 0) return;
            host = target;
            port = (ushort)IPAddress.NetworkToHostOrder((short)networkPort);
        };
        try
        {
            Check(Resolve(out var reference, 0, instance.Index, instance.Name, instance.Type, instance.Domain, callback, 0));
            using var operation = new Operation(reference, callback);
            await Task.Run(() => operation.Pump(timeout, () => host is not null || error != 0, deadline.Token), deadline.Token);
            Check(error);
            if (host is null || port == 0) return [];
            var addresses = new HashSet<IPAddress>();
            error = 0;
            AddressReply addressCallback = (_, flags, index, status, _, address, _, _) =>
            {
                if (status != 0) { error = status; return; }
                if (address == 0 || (flags & Add) == 0) return;
                switch (Marshal.ReadInt16(address))
                {
                    case 2:
                        var ipv4 = new byte[4];
                        Marshal.Copy(address + 4, ipv4, 0, ipv4.Length);
                        addresses.Add(new IPAddress(ipv4));
                        break;
                    case 23:
                        var ipv6 = new byte[16];
                        Marshal.Copy(address + 8, ipv6, 0, ipv6.Length);
                        var ip = new IPAddress(ipv6);
                        if (ip.IsIPv6LinkLocal) ip.ScopeId = index;
                        addresses.Add(ip);
                        break;
                }
            };
            Check(GetAddrInfo(out var addressRef, 0, instance.Index, 3, host, addressCallback, 0));
            using var lookup = new Operation(addressRef, addressCallback);
            try
            {
                await Task.Run(() => lookup.Pump(timeout, () => error != 0, deadline.Token), deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            if (addresses.Count == 0) Check(error);
            return addresses.Select(address => new MdnsEndpoint(instance.Name, instance.Type.TrimEnd('.'), host, address, port)).ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return []; }
    }

    public async Task<IAsyncDisposable> AdvertiseAsync(string instance, string serviceType, int port,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool established = false;
        int error = 0;
        RegisterReply callback = (_, _, status, _, _, _, _) =>
        {
            error = status;
            established = status == 0;
        };
        Check(Register(out var reference, 8, 0, instance, serviceType, "local.", null,
            (ushort)IPAddress.HostToNetworkOrder((short)port), 0, 0, callback, 0));
        var operation = new Operation(reference, callback);
        try
        {
            await Task.Run(() => operation.Pump(timeout, () => established || error != 0, cancellationToken), cancellationToken);
            Check(error);
            if (!established) throw new TimeoutException("Bonjour did not confirm the announcement in time.");
            return operation;
        }
        catch
        {
            await operation.DisposeAsync();
            throw;
        }
    }

    private static void Check(int error)
    {
        if (error != 0) throw new InvalidOperationException($"Bonjour DNS-SD error {error}.");
    }

    private sealed class Operation(nint reference, Delegate callback) : IDisposable, IAsyncDisposable
    {
        private nint active = reference;

        public void Pump(TimeSpan timeout, Func<bool> complete, CancellationToken cancellationToken)
        {
            nint descriptor = RefSockFd(active);
            if (descriptor == -1) throw new InvalidOperationException("Bonjour did not provide a polling socket.");
            using var socket = new Socket(new SafeSocketHandle(descriptor, ownsHandle: false));
            long start = Environment.TickCount64;
            while (!complete() && Environment.TickCount64 - start < timeout.TotalMilliseconds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (socket.Poll(50_000, SelectMode.SelectRead)) Check(ProcessResult(active));
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            nint current = Interlocked.Exchange(ref active, 0);
            if (current != 0) Deallocate(current);
            GC.KeepAlive(callback);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate void BrowseReply(nint reference, uint flags, uint index, int error,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RegisterReply(nint reference, uint flags, int error, nint name, nint type, nint domain, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ResolveReply(nint reference, uint flags, uint index, int error, nint fullName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, ushort txtLength, nint txt, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void AddressReply(nint reference, uint flags, uint index, int error, nint host, nint address, uint ttl, nint context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RecordReply(nint reference, uint flags, uint index, int error, nint fullName, ushort type,
        ushort recordClass, ushort length, nint data, uint ttl, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceBrowse")]
    private static extern int StartBrowse(out nint reference, uint flags, uint index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type, [MarshalAs(UnmanagedType.LPUTF8Str)] string domain,
        BrowseReply callback, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceRegister")]
    private static extern int Register(out nint reference, uint flags, uint index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, [MarshalAs(UnmanagedType.LPUTF8Str)] string? host,
        ushort port, ushort txtLength, nint txt, RegisterReply callback, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceResolve")]
    private static extern int Resolve(out nint reference, uint flags, uint index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string domain, ResolveReply callback, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceGetAddrInfo")]
    private static extern int GetAddrInfo(out nint reference, uint flags, uint index, uint protocols,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host, AddressReply callback, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceQueryRecord")]
    private static extern int QueryRecord(out nint reference, uint flags, uint index,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ushort type, ushort recordClass, RecordReply callback, nint context);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceRefSockFD")]
    private static extern nint RefSockFd(nint reference);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceProcessResult")]
    private static extern int ProcessResult(nint reference);

    [DllImport("dnssd.dll", EntryPoint = "DNSServiceRefDeallocate")]
    private static extern void Deallocate(nint reference);
}
