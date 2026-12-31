using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Ferry.Core.Transport;
using Ferry.Core.Wire;

namespace Ferry.Core;

public enum LinkState { Searching, AppClosed, Declined, Pairing, Connected }

public enum LinkKind { None, Cable, Wifi }

public sealed record LinkStatus
{
    public LinkState State { get; init; }
    public LinkKind Kind { get; init; }
    public PhoneInfo? Phone { get; init; }
    /// <summary>The six digits to compare while pairing.</summary>
    public string? Code { get; init; }
    /// <summary>Over Wi-Fi the person confirms the code on this PC as well.</summary>
    public bool ConfirmHere { get; init; }
    /// <summary>False when Apple's USB service is not installed or not running.</summary>
    public bool CableReady { get; init; } = true;
    /// <summary>Phones on this Wi-Fi that are not paired yet.</summary>
    public IReadOnlyList<NearbyPhone> Nearby { get; init; } = [];
}

/// <summary>The path to the phone went away. Work should wait for the next one and carry on.</summary>
public sealed class LinkLostException(Exception? inner = null) : Exception("The connection to the iPhone was lost.", inner);

/// <summary>
/// Keeps one phone connected: by cable whenever possible, by Wi-Fi otherwise, moving to the
/// cable as soon as it is plugged in.
/// </summary>
public sealed class PhoneLink(PairingStore store, UsbMux? usb = null) : IAsyncDisposable
{
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(8), PingEvery = TimeSpan.FromSeconds(2);

    readonly UsbMux _usb = usb ?? new UsbMux();
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _wake = new(0);
    readonly Lock _gate = new();
    readonly HashSet<string> _declined = [];
    readonly Dictionary<IPAddress, DateTime> _ignoreUntil = [];
    TaskCompletionSource<Session> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource<bool>? _answer;
    IReadOnlyList<NearbyPhone> _nearby = [];
    volatile IPEndPoint? _wanted;
    volatile bool _cableReady = true;
    Task _work = Task.CompletedTask;

    public LinkStatus Status { get; private set; } = new();
    public event Action<LinkStatus>? StatusChanged;
    public event Action<PhoneEvent>? EventReceived;

    /// <summary>Passed on to the phone with the next ping.</summary>
    public PcActivity? Activity { get; set; }

    /// <summary>Turned off only by tests that need to stay on Wi-Fi.</summary>
    public bool UseCable { get; set; } = true;

    public void Start() => _work = Task.WhenAll(Task.Run(RunAsync), Task.Run(BrowseAsync));

    /// <summary>Connects to a phone on Wi-Fi, pairing if needed.</summary>
    public void Connect(IPEndPoint address)
    {
        lock (_gate) _ignoreUntil.Remove(address.Address);
        _wanted = address;
        _wake.Release();
    }

    /// <summary>Asks a phone that declined once more.</summary>
    public void TryAgain()
    {
        lock (_gate) _declined.Clear();
        _wake.Release();
    }

    /// <summary>The person's verdict on the code shown on this PC.</summary>
    public void AnswerPairing(bool codesMatch) => _answer?.TrySetResult(codesMatch);

    public void Forget(string phoneId)
    {
        store.Forget(phoneId);
        CurrentSession?.End();
    }

    Session? CurrentSession => _next.Task.IsCompletedSuccessfully ? _next.Task.Result : null;

    /// <summary>
    /// Runs one piece of work on a free connection, waiting for the phone if it is away.
    /// Throws LinkLostException when the path dies under it.
    /// </summary>
    public async Task<T> UseAsync<T>(Func<PhoneConnection, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var session = await _next.Task.WaitAsync(ct);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Ended);
        PhoneConnection? phone = null;
        try
        {
            phone = await session.TakeAsync(both.Token);
            var result = await work(phone, both.Token);
            session.Return(phone);
            return result;
        }
        catch (PhoneException)
        {
            session.Return(phone!);
            throw;
        }
        catch (Exception e)
        {
            phone?.Dispose();
            ct.ThrowIfCancellationRequested();
            throw IsLinkLoss(e) ? new LinkLostException(e) : e;
        }
    }

    static bool IsLinkLoss(Exception e) => e is IOException or SocketException or ObjectDisposedException
        or InvalidDataException or CryptographicException or OperationCanceledException or NotPairedException;

    async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await FindAsync(ct) is { } route) await HoldAsync(route, ct);
                else await _wake.WaitAsync(TimeSpan.FromSeconds(1), ct);
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    sealed record Route(LinkKind Kind, Func<CancellationToken, Task<Stream>> Dial, bool MayPair, string? Udid = null, IPAddress? Address = null);

    async Task<Route?> FindAsync(CancellationToken ct)
    {
        var state = LinkState.Searching;
        if (UseCable)
        {
            var (route, found) = await FindCableAsync(ct);
            if (route is not null) return route;
            state = found;
        }
        if (await FindWifiAsync(ct) is { } wifi) return wifi;
        Show(new LinkStatus { State = state });
        return null;
    }

    async Task<(Route?, LinkState)> FindCableAsync(CancellationToken ct)
    {
        var state = LinkState.Searching;
        IReadOnlyList<UsbDevice> devices;
        try
        {
            devices = await _usb.ListAsync(ct);
            _cableReady = true;
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            _cableReady = false;
            return (null, state);
        }

        lock (_gate) _declined.IntersectWith(devices.Select(d => d.Udid)); // Unplugging clears a refusal.
        foreach (var device in devices)
        {
            bool declined;
            lock (_gate) declined = _declined.Contains(device.Udid);
            if (declined) { state = LinkState.Declined; continue; }
            try
            {
                Task<Stream> Dial(CancellationToken t) => _usb.ConnectAsync(device.Id, Protocol.Port, t);
                return (new Route(LinkKind.Cable, StartingWith(await Dial(ct), Dial), MayPair: true, Udid: device.Udid), state);
            }
            catch (Exception e) when (e is IOException or SocketException) { state = LinkState.AppClosed; }
        }
        return (null, state);
    }

    async Task<Route?> FindWifiAsync(CancellationToken ct)
    {
        var wanted = _wanted;
        var candidates = new List<IPEndPoint>();
        if (wanted is not null) candidates.Add(wanted);
        var phones = store.Phones;
        candidates.AddRange(_nearby.Where(n => phones.Any(p => p.Id == n.Id)).Select(n => new IPEndPoint(n.Address, n.Port)));
        candidates.AddRange(phones.SelectMany(p => p.Addresses).Select(a => IPAddress.TryParse(a, out var ip) ? new IPEndPoint(ip, Protocol.Port) : null).OfType<IPEndPoint>());
        lock (_gate) candidates.RemoveAll(c => _ignoreUntil.TryGetValue(c.Address, out var until) && until > DateTime.UtcNow);
        if (candidates.Count == 0) return null;

        // Try them all at once and take the first that answers.
        var attempts = candidates.Distinct().Select(c => (c, dial: DialAsync(c, ct))).ToList();
        Route? chosen = null;
        while (attempts.Count > 0)
        {
            await Task.WhenAny(attempts.Select(a => a.dial));
            foreach (var attempt in attempts.Where(a => a.dial.IsCompleted).ToList())
            {
                attempts.Remove(attempt);
                if (!attempt.dial.IsCompletedSuccessfully) { _ = attempt.dial.Exception; continue; }
                if (chosen is not null) { attempt.dial.Result.Dispose(); continue; }
                Task<Stream> Dial(CancellationToken t) => DialAsync(attempt.c, t);
                chosen = new Route(LinkKind.Wifi, StartingWith(attempt.dial.Result, Dial), MayPair: attempt.c.Equals(wanted), Address: attempt.c.Address);
            }
            if (chosen is null) continue;
            foreach (var late in attempts)
                _ = late.dial.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
            return chosen;
        }
        if (wanted is not null) _wanted = null; // Not there; the person can ask again.
        return null;
    }

    static async Task<Stream> DialAsync(IPEndPoint address, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2.5));
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, limit.Token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Hands out the stream that is already open once, then dials.</summary>
    static Func<CancellationToken, Task<Stream>> StartingWith(Stream open, Func<CancellationToken, Task<Stream>> dial)
    {
        Stream? ready = open;
        return ct => Interlocked.Exchange(ref ready, null) is { } stream ? Task.FromResult(stream) : dial(ct);
    }

    async Task HoldAsync(Route route, CancellationToken ct)
    {
        Secured secured;
        try
        {
            secured = await SecureAsync(route, ct);
        }
        catch (PairingDeclinedException e)
        {
            if (route.Udid is not null) lock (_gate) _declined.Add(route.Udid); // FindCableAsync shows it until the cable is pulled.
            else await ShowWifiRefusalAsync(e.OnThisPc, ct);
            return;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Another device has this address now, or the app is asleep. Do not hammer it.
            if (route.Address is not null) lock (_gate) _ignoreUntil[route.Address] = DateTime.UtcNow.AddSeconds(route.MayPair ? 0 : 15);
            if (route.MayPair && route.Kind == LinkKind.Wifi) _wanted = null;
            Show(new LinkStatus { State = route.Kind == LinkKind.Cable ? LinkState.AppClosed : LinkState.Searching });
            await Task.Delay(1000, ct);
            return;
        }

        using var control = new PhoneConnection(secured.Channel);
        PhoneInfo info;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Silence);
            info = await control.CallAsync<PhoneInfo>(new { op = "info" }, limit.Token);
        }
        store.Save(new PairedPhone(secured.Peer.Id, info.Name, secured.PairKey, info.Addresses));

        var session = new Session(route.Dial, store.Me, secured);
        Show(new LinkStatus { State = LinkState.Connected, Kind = route.Kind, Phone = info });
        _next.TrySetResult(session);
        try
        {
            await ListenAsync(control, session, route, ct);
        }
        finally
        {
            _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.End();
            Show(new LinkStatus { State = LinkState.Searching });
        }
    }

    /// <summary>Shows for a moment that the phone said no. Asking again meanwhile keeps the address.</summary>
    async Task ShowWifiRefusalAsync(bool onThisPc, CancellationToken ct)
    {
        while (_wake.Wait(0, CancellationToken.None)) { }
        if (!onThisPc)
        {
            Show(new LinkStatus { State = LinkState.Declined });
            if (await _wake.WaitAsync(TimeSpan.FromSeconds(10), ct)) return;
        }
        _wanted = null;
    }

    async Task<Secured> SecureAsync(Route route, CancellationToken ct)
    {
        if (store.Phones.Count > 0)
        {
            var stream = await route.Dial(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Silence);
                return await Handshake.ResumeAsync(stream, store.Me, store.KeyFor, limit.Token);
            }
            catch (NotPairedException) when (route.MayPair) { stream.Dispose(); }
            catch { stream.Dispose(); throw; }
        }
        if (!route.MayPair) throw new NotPairedException();

        var fresh = await route.Dial(ct);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            var answer = _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool wifi = route.Kind == LinkKind.Wifi;
            return await Handshake.PairAsync(
                fresh, store.Me,
                (code, phone) => Show(new LinkStatus { State = LinkState.Pairing, Kind = route.Kind, Code = code, ConfirmHere = wifi, Phone = new PhoneInfo { Name = phone.Name } }),
                t => wifi ? answer.Task.WaitAsync(t) : Task.FromResult(true),
                limit.Token);
        }
        catch { fresh.Dispose(); throw; }
        finally { _answer = null; }
    }

    async Task ListenAsync(PhoneConnection control, Session session, Route route, CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Ended);
        await control.StartEventsAsync(done.Token);
        var tasks = new List<Task> { ReceiveEvents(), Ping() };
        if (route.Kind == LinkKind.Wifi && UseCable) tasks.Add(WaitForCableAsync(done.Token));
        await Task.WhenAny(tasks);
        done.Cancel();
        control.Dispose();
        try { await Task.WhenAll(tasks); } catch (Exception) { } // How it ended does not matter: the loop looks for the next path.

        async Task ReceiveEvents()
        {
            while (true)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(done.Token);
                limit.CancelAfter(Silence);
                var message = await control.NextEventAsync(limit.Token);
                if (message.Event == "ping" && Status is { State: LinkState.Connected, Phone: { } phone } status
                    && (message.Battery != phone.Battery || message.Charging != phone.Charging))
                    Show(status with { Phone = phone with { Battery = message.Battery ?? -1, Charging = message.Charging ?? false } });
                EventReceived?.Invoke(message);
            }
        }

        async Task Ping()
        {
            while (true)
            {
                await Task.Delay(Activity is null ? PingEvery : PingEvery / 4, done.Token);
                await control.PingAsync(Activity, done.Token);
            }
        }
    }

    /// <summary>Returns when a paired phone answers on the cable, so the Wi-Fi session can step aside.</summary>
    async Task WaitForCableAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(1500, ct);
            try
            {
                foreach (var device in await _usb.ListAsync(ct))
                {
                    using var stream = await _usb.ConnectAsync(device.Id, Protocol.Port, ct);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    limit.CancelAfter(Silence);
                    (await Handshake.ResumeAsync(stream, store.Me, store.KeyFor, limit.Token)).Channel.Dispose();
                    return;
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { } // No cable, or not our phone: stay on Wi-Fi.
        }
    }

    async Task BrowseAsync()
    {
        var ct = _stop.Token;
        try
        {
            while (true)
            {
                if (Status.State is not (LinkState.Connected or LinkState.Pairing))
                {
                    _nearby = await Bonjour.BrowseAsync(TimeSpan.FromSeconds(1.5), ct);
                    if (Status.State is not (LinkState.Connected or LinkState.Pairing)) Show(Status);
                }
                await Task.Delay(1500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    void Show(LinkStatus status)
    {
        lock (_gate)
        {
            var phones = store.Phones;
            status = status with
            {
                CableReady = _cableReady,
                Nearby = [.. _nearby.Where(n => phones.All(p => p.Id != n.Id)).OrderBy(n => n.Id, StringComparer.Ordinal)],
            };
            if (status with { Nearby = Status.Nearby } == Status && status.Nearby.SequenceEqual(Status.Nearby)) return;
            Status = status;
        }
        StatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        CurrentSession?.End();
        try { await _work.WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
    }

    /// <summary>One live path to one phone, with the idle connections on it.</summary>
    sealed class Session(Func<CancellationToken, Task<Stream>> dial, Peer me, Secured secured)
    {
        readonly CancellationTokenSource _ended = new();
        readonly ConcurrentBag<PhoneConnection> _idle = [];

        public CancellationToken Ended => _ended.Token;

        public async Task<PhoneConnection> TakeAsync(CancellationToken ct)
        {
            if (_idle.TryTake(out var idle)) return idle;
            var stream = await dial(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Silence);
                var link = await Handshake.ResumeAsync(stream, me, id => id == secured.Peer.Id ? secured.PairKey : null, limit.Token);
                return new PhoneConnection(link.Channel);
            }
            catch { stream.Dispose(); throw; }
        }

        public void Return(PhoneConnection phone)
        {
            if (!phone.Reusable || _ended.IsCancellationRequested) phone.Dispose();
            else _idle.Add(phone);
        }

        public void End()
        {
            _ended.Cancel();
            while (_idle.TryTake(out var phone)) phone.Dispose();
        }
    }
}
