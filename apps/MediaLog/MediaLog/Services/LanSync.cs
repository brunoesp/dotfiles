using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MediaLog.Services;

/// <summary>Another MediaLog seen on the local network.</summary>
public sealed record LanPeer(Guid Id, string Name, IPEndPoint Endpoint, DateTimeOffset SeenAt);

/// <summary>A device paired with this one: they share a secret key that protects every exchange.</summary>
public sealed class PairedDevice
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>Base64 AES-256 key agreed while pairing.</summary>
    public string Key { get; set; } = "";

    public DateTimeOffset? LastSync { get; set; }
}

/// <summary>Messages exchanged over TCP (inside the encrypted envelope once paired).</summary>
public sealed class LanMessage
{
    public string Type { get; set; } = "";
    public long Time { get; set; }
    public string? Name { get; set; }
    public string? Hash { get; set; }
    public string? Library { get; set; }
    public string? Nonce { get; set; }
    public string? Proof { get; set; }
    public string? Data { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LanMessage))]
internal partial class LanJsonContext : JsonSerializerContext;

/// <summary>
/// Direct sync between MediaLog apps on the same network, without any cloud service.
/// <list type="bullet">
/// <item>Discovery: each app announces itself by UDP broadcast every few seconds; an app that
///   hears an announcement answers directly, so devices that can't receive broadcasts (some
///   phones) still learn about the others.</item>
/// <item>Pairing, once per pair of devices: the device asked shows a 6-digit code that is typed on
///   the other one; they then agree on a random key, sent encrypted with the code.</item>
/// <item>Afterwards every TCP exchange is encrypted and authenticated with that key (AES-GCM),
///   and old messages are refused, so other devices on the network can't read or change the
///   library.</item>
/// </list>
/// What to do with a request (merge, show a code…) is up to the handlers set by the view model.
/// </summary>
public sealed class LanSyncService : IDisposable
{
    public const int DiscoveryPort = 47830;
    public const int DefaultTcpPort = 47831;
    private const string Magic = "MEDIALOG1";
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private readonly Guid _id;
    private readonly string _name;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, LanPeer> _peers = new();
    private UdpClient? _udp;
    private TcpListener? _tcp;
    private int _tcpPort;

    public LanSyncService(Guid id, string name)
    {
        _id = id;
        _name = name;
    }

    /// <summary>Key for a paired device (null = not paired).</summary>
    public Func<Guid, byte[]?> KeyFor { get; set; } = _ => null;

    /// <summary>A device asks to pair: show this code to the user.</summary>
    public Action<Guid, string, string>? PairingRequested { get; set; }

    /// <summary>The code the user should type on the other device, if pairing is open.</summary>
    public Func<Guid, string?> PairingCodeFor { get; set; } = _ => null;

    /// <summary>A pairing completed on this (asked) side.</summary>
    public Action<PairedDevice>? Paired { get; set; }

    /// <summary>Handles a sync request from a paired device; returns the reply.</summary>
    public Func<Guid, LanMessage, Task<LanMessage>>? SyncRequested { get; set; }

    /// <summary>Peers list changed (new device or one gone).</summary>
    public event Action? PeersChanged;

    public string? Error { get; private set; }

    /// <summary>Devices heard from in the last 30 seconds.</summary>
    public IReadOnlyList<LanPeer> Peers =>
        _peers.Values.Where(p => DateTimeOffset.Now - p.SeenAt < TimeSpan.FromSeconds(30)).OrderBy(p => p.Name).ToList();

    public void Start()
    {
        try
        {
            _tcp = new TcpListener(IPAddress.Any, DefaultTcpPort);
            try
            {
                _tcp.Start();
            }
            catch (SocketException)
            {
                _tcp = new TcpListener(IPAddress.Any, 0); // port taken: any free one (it's announced)
                _tcp.Start();
            }
            _tcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            _ = AcceptLoop(_tcp, _cts.Token);

            _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _ = ReceiveLoop(_udp, _cts.Token);
            _ = AnnounceLoop(_cts.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp?.Dispose();
        _tcp?.Stop();
    }

    // --- Discovery -----------------------------------------------------------------------------

    private byte[] Announcement(bool reply) =>
        Encoding.UTF8.GetBytes($"{Magic}|{(reply ? "R" : "A")}|{_id}|{_tcpPort}|{_name.Replace('|', ' ')}");

    /// <summary>Announces this device now (also done every few seconds).</summary>
    public void Announce()
    {
        if (_udp is null)
            return;
        var data = Announcement(false);
        foreach (var address in BroadcastAddresses())
        {
            try
            {
                _udp.Send(data, data.Length, new IPEndPoint(address, DiscoveryPort));
            }
            catch (SocketException)
            {
            }
        }
    }

    private async Task AnnounceLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Announce();
            // Forget devices that went quiet.
            var gone = _peers.Values.Where(p => DateTimeOffset.Now - p.SeenAt > TimeSpan.FromSeconds(30)).ToList();
            foreach (var peer in gone)
                _peers.TryRemove(peer.Id, out _);
            if (gone.Count > 0)
                PeersChanged?.Invoke();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReceiveLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (ct.IsCancellationRequested)
                    return;
                continue;
            }
            var parts = Encoding.UTF8.GetString(result.Buffer).Split('|', 5);
            if (parts.Length != 5 || parts[0] != Magic || !Guid.TryParse(parts[2], out var id) || id == _id
                || !int.TryParse(parts[3], out var port))
                continue;
            var isNew = !_peers.ContainsKey(id);
            _peers[id] = new LanPeer(id, parts[4], new IPEndPoint(result.RemoteEndPoint.Address, port), DateTimeOffset.Now);
            // Answer an announcement directly (reaches devices that don't receive broadcasts).
            if (parts[1] == "A")
            {
                var reply = Announcement(true);
                try
                {
                    await udp.SendAsync(reply, reply.Length, new IPEndPoint(result.RemoteEndPoint.Address, DiscoveryPort));
                }
                catch (SocketException)
                {
                }
            }
            if (isNew)
                PeersChanged?.Invoke();
        }
    }

    private static List<IPAddress> BroadcastAddresses()
    {
        var addresses = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                        continue;
                    var ip = unicast.Address.GetAddressBytes();
                    var mask = unicast.IPv4Mask.GetAddressBytes();
                    if (mask.All(b => b == 0))
                        continue;
                    var broadcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        broadcast[i] = (byte)(ip[i] | ~mask[i]);
                    addresses.Add(new IPAddress(broadcast));
                }
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or NotImplementedException)
        {
            // Plain broadcast only.
        }
        return addresses.Distinct().ToList();
    }

    // --- TCP: framing and encryption ------------------------------------------------------------

    private static async Task WriteFrame(Stream stream, byte[] data, CancellationToken ct)
    {
        var length = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length));
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<byte[]> ReadFrame(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header));
        if (length is < 0 or > 64 * 1024 * 1024)
            throw new IOException("Bad message size.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, ct);
        return data;
    }

    /// <summary>Frame: sender id (16) | 0 = plain, 1 = encrypted | payload.</summary>
    private static byte[] Pack(Guid from, LanMessage message, byte[]? key)
    {
        message.Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var json = JsonSerializer.SerializeToUtf8Bytes(message, LanJsonContext.Default.LanMessage);
        var body = key is null ? json : Encrypt(key, json, from.ToByteArray());
        var frame = new byte[17 + body.Length];
        from.ToByteArray().CopyTo(frame, 0);
        frame[16] = key is null ? (byte)0 : (byte)1;
        body.CopyTo(frame, 17);
        return frame;
    }

    private (Guid From, LanMessage Message, bool Encrypted) Unpack(byte[] frame, Func<Guid, byte[]?> keyFor)
    {
        if (frame.Length < 17)
            throw new IOException("Bad message.");
        var from = new Guid(frame.AsSpan(0, 16));
        var encrypted = frame[16] == 1;
        var body = frame.AsSpan(17).ToArray();
        if (encrypted)
        {
            var key = keyFor(from) ?? throw new IOException("Not paired.");
            body = Decrypt(key, body, from.ToByteArray()); // throws if tampered / wrong key
        }
        var message = JsonSerializer.Deserialize(body, LanJsonContext.Default.LanMessage) ?? throw new IOException("Bad message.");
        if (encrypted && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - message.Time) > MaxAge.TotalMilliseconds)
            throw new IOException("Old message refused (check both devices' clocks).");
        return (from, message, encrypted);
    }

    private static byte[] Encrypt(byte[] key, byte[] plain, byte[] associated)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var result = new byte[12 + 16 + plain.Length];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, result.AsSpan(28), result.AsSpan(12, 16), associated);
        nonce.CopyTo(result, 0);
        return result;
    }

    private static byte[] Decrypt(byte[] key, byte[] data, byte[] associated)
    {
        if (data.Length < 28)
            throw new IOException("Bad message.");
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain, associated);
        return plain;
    }

    private static byte[] CodeKey(string code, string nonceA, string nonceB) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes("medialog-pair|" + nonceA + "|" + nonceB),
            100_000, HashAlgorithmName.SHA256, 32);

    // --- Server side ------------------------------------------------------------------------------

    private readonly ConcurrentDictionary<Guid, int> _pairAttempts = new();

    private async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(() => Serve(client, ct), ct);
        }
    }

    private async Task Serve(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            var stream = client.GetStream();
            while (true)
            {
                byte[] frame;
                try
                {
                    frame = await ReadFrame(stream, timeout.Token);
                }
                catch (EndOfStreamException)
                {
                    return;
                }
                var (from, message, encrypted) = Unpack(frame, KeyFor);
                var reply = await Handle(from, message, encrypted);
                var key = encrypted ? KeyFor(from) : null;
                await WriteFrame(stream, Pack(_id, reply, key), timeout.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                                       or CryptographicException or JsonException or ObjectDisposedException)
        {
            // Dropped connection or a message that isn't for us: ignore.
        }
    }

    private async Task<LanMessage> Handle(Guid from, LanMessage message, bool encrypted)
    {
        switch (message.Type)
        {
            case "pair-start" when !encrypted:
            {
                // Show a code on this device; the other one asks the user to type it.
                var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
                _pairAttempts[from] = 0;
                PairingRequested?.Invoke(from, message.Name ?? "Another device", code);
                return new LanMessage { Type = "pair-code-shown", Name = _name };
            }
            case "pair-finish" when !encrypted:
            {
                var code = PairingCodeFor(from);
                var attempts = _pairAttempts.AddOrUpdate(from, 1, (_, n) => n + 1);
                if (code is null || attempts > 5 || message.Nonce is null || message.Proof is null)
                    return new LanMessage { Type = "pair-refused" };
                var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes("proof|" + message.Nonce));
                if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromBase64String(message.Proof)))
                    return new LanMessage { Type = "pair-refused" };
                var key = RandomNumberGenerator.GetBytes(32);
                var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                var sealedKey = Encrypt(CodeKey(code, nonce, message.Nonce), key, from.ToByteArray());
                Paired?.Invoke(new PairedDevice { Id = from, Name = message.Name ?? "Another device", Key = Convert.ToBase64String(key) });
                return new LanMessage { Type = "pair-ok", Name = _name, Nonce = nonce, Data = Convert.ToBase64String(sealedKey) };
            }
            case "sync" when encrypted && SyncRequested is { } handler:
                return await handler(from, message);
            case "ping" when encrypted:
                return new LanMessage { Type = "pong", Name = _name };
            default:
                return new LanMessage { Type = encrypted ? "unknown" : "not-paired" };
        }
    }

    // --- Client side ------------------------------------------------------------------------------

    /// <summary>One connection to a device for a series of request/reply exchanges.</summary>
    public sealed class Session : IDisposable
    {
        private readonly LanSyncService _owner;
        private readonly TcpClient _client;
        private readonly byte[]? _key;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(1));

        internal Session(LanSyncService owner, TcpClient client, byte[]? key)
        {
            _owner = owner;
            _client = client;
            _key = key;
        }

        public async Task<LanMessage> SendAsync(LanMessage message)
        {
            var stream = _client.GetStream();
            await WriteFrame(stream, Pack(_owner._id, message, _key), _timeout.Token);
            var (_, reply, _) = _owner.Unpack(await ReadFrame(stream, _timeout.Token), id => _key);
            return reply;
        }

        public void Dispose()
        {
            _client.Dispose();
            _timeout.Dispose();
        }
    }

    public async Task<Session> ConnectAsync(LanPeer peer, byte[]? key)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await client.ConnectAsync(peer.Endpoint, timeout.Token);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return new Session(this, client, key);
    }

    /// <summary>Step 1 of pairing: the other device shows a code.</summary>
    public async Task<bool> StartPairingAsync(LanPeer peer)
    {
        using var session = await ConnectAsync(peer, null);
        var reply = await session.SendAsync(new LanMessage { Type = "pair-start", Name = _name });
        return reply.Type == "pair-code-shown";
    }

    /// <summary>Step 2 of pairing: prove the code and receive the shared key.</summary>
    public async Task<PairedDevice?> FinishPairingAsync(LanPeer peer, string code)
    {
        code = new string(code.Where(char.IsDigit).ToArray());
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var proof = HMACSHA256.HashData(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes("proof|" + nonce));
        using var session = await ConnectAsync(peer, null);
        var reply = await session.SendAsync(new LanMessage
        {
            Type = "pair-finish", Name = _name, Nonce = nonce, Proof = Convert.ToBase64String(proof),
        });
        if (reply.Type != "pair-ok" || reply.Nonce is null || reply.Data is null)
            return null;
        var key = Decrypt(CodeKey(code, reply.Nonce, nonce), Convert.FromBase64String(reply.Data), _id.ToByteArray());
        return new PairedDevice { Id = peer.Id, Name = reply.Name ?? peer.Name, Key = Convert.ToBase64String(key) };
    }
}
