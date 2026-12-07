using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace SpireAdvisor.Net;

/// <summary>An inference request for advisor_server.py: JSON header + OBS frame bytes.</summary>
public sealed class Request
{
    public JsonObject Header = new JsonObject();
    public byte[] Frame = Array.Empty<byte>();
    public long Serial;
    public int Episode;
    public bool PreservePredecessor;
    public bool RetryOnDisconnect;
    public bool RequiresMultiplayerHistory;
}

/// <summary>
/// Asynchronous TCP client for advisor_server.py, owned by one background thread so the game's main thread
/// never blocks on network I/O. New requests supersede unsent older ones; dropped or refused connections
/// retry automatically and increment <see cref="ConnectGeneration"/> on every fresh handshake.
/// </summary>
public sealed class AdvisorClient : IDisposable
{
    internal const string MultiplayerHistoryUnsupported = "multiplayer_history_unsupported";
    private readonly string _host;
    private readonly int _port;
    private readonly Thread _thread;
    private readonly object _lock = new object();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);
    private readonly AutoResetEvent _reconnectWake = new AutoResetEvent(false);
    private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
    private TcpClient? _activeTcp;
    private int _inFlightEpisode = -1;
    private int _finishedEpisode = -1;
    private readonly Queue<Request> _orderedRequests = new Queue<Request>();
    private Request? _pending;
    private JsonObject? _reply;
    private long _replySerial;
    private int _replyEpisode;
    private long _replyOrder;
    private long _responseOrder;
    private readonly Queue<Request> _controlQueue = new Queue<Request>();
    private readonly Queue<(long Serial, long Order, JsonObject Reply)> _controlReplies = new Queue<(long, long, JsonObject)>();
    private volatile JsonObject? _hello;
    private int _connectGeneration;
    private volatile bool _stop;
    private int _disposed;

    public volatile bool Connected;
    public int ConnectGeneration => Volatile.Read(ref _connectGeneration);
    public volatile string Status = "";
    public JsonObject? Hello
    {
        get => _hello;
        private set => _hello = value;
    }

    public AdvisorClient(string host, int port)
    {
        _host = host;
        _port = port;
        _thread = new Thread(Run) { IsBackground = true, Name = "SpireAdvisor.net" };
        _thread.Start();
    }

    public void Post(Request r)
    {
        if (_stop) return;
        lock (_lock)
        {
            if (r.Episode <= _finishedEpisode)
            {
                return;
            }
            if (r.PreservePredecessor)
            {
                // Keep the source frame and the request that commits its action in wire order.
                if (_pending != null)
                {
                    _orderedRequests.Enqueue(_pending);
                    _pending = null;
                }
                _orderedRequests.Enqueue(r);
            }
            else
            {
                _pending = r;
            }
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    public void EndEpisodesThrough(int episode)
    {
        TcpClient? interrupted = null;
        lock (_lock)
        {
            if (episode <= _finishedEpisode)
            {
                return;
            }
            _finishedEpisode = episode;
            int queued = _orderedRequests.Count;
            for (int i = 0; i < queued; i++)
            {
                Request request = _orderedRequests.Dequeue();
                if (request.Episode > episode)
                {
                    _orderedRequests.Enqueue(request);
                }
            }
            if (_pending?.Episode <= episode)
            {
                _pending = null;
            }
            if (_replyEpisode <= episode)
            {
                _reply = null;
            }
            if (_inFlightEpisode >= 0 && _inFlightEpisode <= episode)
            {
                interrupted = _activeTcp;
                _activeTcp = null;
                _inFlightEpisode = -1;
            }
        }
        interrupted?.Dispose();
        WakeReconnect();
    }

    /// <summary>Queues a control request (list_models / select_model) that is never superseded by inference frames.</summary>
    public void PostControl(Request r)
    {
        if (_stop) return;
        lock (_lock)
        {
            if (_controlQueue.Count < 16)
            {
                _controlQueue.Enqueue(r);
            }
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Signals the client to exit reconnect backoff early and attempt reconnecting immediately.</summary>
    public void WakeReconnect()
    {
        if (_stop) return;
        try { _reconnectWake.Set(); } catch (ObjectDisposedException) { }
    }

    /// <summary>The newest reply not taken yet, with the serial of its request.</summary>
    public JsonObject? TakeReply(out long serial, out int episode, out long order)
    {
        lock (_lock)
        {
            JsonObject? r = _reply;
            serial = _replySerial;
            episode = _replyEpisode;
            order = _replyOrder;
            _reply = null;
            return r;
        }
    }

    /// <summary>Dequeues the next control reply (list_models / select_model), or null when empty.</summary>
    public JsonObject? TakeControlReply(out long serial, out long order)
    {
        lock (_lock)
        {
            if (_controlReplies.Count == 0)
            {
                serial = 0;
                order = 0;
                return null;
            }
            var item = _controlReplies.Dequeue();
            serial = item.Serial;
            order = item.Order;
            return item.Reply;
        }
    }

    private void Run()
    {
        Request? retryOrdered = null;
        while (!_stop)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_host) || _port <= 0 || _port > 65535)
                {
                    throw new InvalidDataException($"invalid server endpoint '{_host}:{_port}'");
                }

                using TcpClient tcp = new TcpClient { NoDelay = true };
                lock (_lock)
                {
                    if (_stop) break;
                    _activeTcp = tcp;
                }
                try
                {
                    using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    connectCts.CancelAfter(5000);
                    tcp.ConnectAsync(_host.Trim(), _port, connectCts.Token).AsTask().GetAwaiter().GetResult();

                    using NetworkStream s = tcp.GetStream();
                    s.ReadTimeout = 90000;
                    s.WriteTimeout = 10000;

                    JsonObject helloReq = new JsonObject
                    {
                        ["op"] = "hello",
                        ["client"] = "SpireAdvisor/" + Entry.Version,
                    };
                    JsonObject hello = Exchange(s, helloReq, Array.Empty<byte>());
                    bool multiplayerSupported = Supports(hello, "multiplayer_history")
                        && Supports(hello, "frame_reset_flags_validation");

                    // Re-sync solo inference and model controls from Hello. A pending multiplayer
                    // frame can still be the source of a local action and must survive reconnect.
                    lock (_lock)
                    {
                        if (_pending?.RequiresMultiplayerHistory != true)
                        {
                            _pending = null;
                        }
                        _reply = null;
                        _controlQueue.Clear();
                        _controlReplies.Clear();
                    }

                    // Publish Hello and Connected BEFORE incrementing ConnectGeneration (full memory barrier)
                    // so main-thread observers never see a new generation while Connected is still false.
                    Hello = hello;
                    Status = "";
                    Connected = true;
                    Interlocked.Increment(ref _connectGeneration);

                    while (!_stop)
                    {
                        Request? r;
                        bool isControl = false;
                        lock (_lock)
                        {
                            if (!ReferenceEquals(_activeTcp, tcp))
                            {
                                break;
                            }
                            if (retryOrdered?.Episode <= _finishedEpisode)
                            {
                                retryOrdered = null;
                            }
                            r = retryOrdered;
                            if (r == null && _orderedRequests.Count != 0)
                            {
                                r = retryOrdered = _orderedRequests.Dequeue();
                            }
                            else if (r == null && _controlQueue.Count != 0)
                            {
                                r = _controlQueue.Dequeue();
                                isControl = true;
                            }
                            else if (r == null && _pending != null)
                            {
                                r = _pending;
                                _pending = null;
                                // A later action can reference this frame even if it is
                                // still in flight when the connection drops.
                                if (r.RetryOnDisconnect)
                                {
                                    retryOrdered = r;
                                }
                            }
                            _inFlightEpisode = isControl ? -1 : r?.Episode ?? -1;
                        }
                        if (r == null)
                        {
                            if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Client.Available == 0)
                            {
                                throw new IOException("server closed idle connection");
                            }
                            _wake.WaitOne(250);
                            continue;
                        }
                        JsonObject reply = r.RequiresMultiplayerHistory && !multiplayerSupported
                            ? new JsonObject { ["ok"] = false, ["error"] = MultiplayerHistoryUnsupported }
                            : Exchange(s, r.Header, r.Frame);
                        retryOrdered = null;
                        lock (_lock)
                        {
                            _inFlightEpisode = -1;
                            long order = ++_responseOrder;
                            if (isControl)
                            {
                                _controlReplies.Enqueue((r.Serial, order, reply));
                            }
                            else if (ReferenceEquals(_activeTcp, tcp) && r.Episode > _finishedEpisode)
                            {
                                _reply = reply;
                                _replySerial = r.Serial;
                                _replyEpisode = r.Episode;
                                _replyOrder = order;
                            }
                        }
                    }
                }
                finally
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_activeTcp, tcp))
                        {
                            _activeTcp = null;
                            _inFlightEpisode = -1;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or JsonException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
            {
                Connected = false;
                if (_stop) break;
                Status = e is OperationCanceledException ? "connection timed out" : e.Message;
                WaitBackoff(3000);
            }
            catch (Exception e)
            {
                Connected = false;
                if (_stop) break;
                Log.Error("advisor client unexpected error: " + e);
                Status = e.Message;
                WaitBackoff(3000);
            }
        }
        Connected = false;
    }

    private void WaitBackoff(int ms)
    {
        if (_stop) return;
        try { _reconnectWake.WaitOne(ms); } catch (ObjectDisposedException) { }
    }

    private static bool Supports(JsonObject hello, string capability) =>
        hello[capability] is JsonValue value && value.TryGetValue<bool>(out bool supported) && supported;

    private static JsonObject Exchange(NetworkStream s, JsonObject header, byte[] frame)
    {
        byte[] json = Encoding.UTF8.GetBytes(header.ToJsonString());
        byte[] msg = new byte[8 + json.Length + frame.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)(4 + json.Length + frame.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(4, 4), (uint)json.Length);
        json.CopyTo(msg, 8);
        frame.CopyTo(msg, 8 + json.Length);
        s.Write(msg);
        byte[] len = ReadExactly(s, 4);
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(len);
        if (n <= 0 || n > 64 << 20)
        {
            throw new InvalidDataException("bad reply length " + n);
        }
        JsonNode? node = JsonNode.Parse(ReadExactly(s, n));
        return node as JsonObject ?? throw new InvalidDataException("reply is not a JSON object");
    }

    private static byte[] ReadExactly(NetworkStream s, int n)
    {
        byte[] b = new byte[n];
        int got = 0;
        while (got < n)
        {
            int k = s.Read(b, got, n - got);
            if (k <= 0)
            {
                throw new IOException("server closed the connection");
            }
            got += k;
        }
        return b;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stop = true;
        try { _disposeCts.Cancel(); } catch { }
        TcpClient? tcp;
        lock (_lock)
        {
            tcp = _activeTcp;
        }
        try { tcp?.Close(); } catch { }
        try { _wake.Set(); } catch { }
        try { _reconnectWake.Set(); } catch { }

        bool joined = false;
        try
        {
            if (Thread.CurrentThread != _thread && _thread.IsAlive)
            {
                joined = _thread.Join(2000);
            }
            else
            {
                joined = !_thread.IsAlive;
            }
        }
        catch { }

        if (joined)
        {
            try { _wake.Dispose(); } catch { }
            try { _reconnectWake.Dispose(); } catch { }
            try { _disposeCts.Dispose(); } catch { }
        }
    }
}
