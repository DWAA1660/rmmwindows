using System.Net.WebSockets;
using System.Text.Json;
using LibraryRmm.Support;

namespace LibraryRmm.Agent.LinuxDesktop;

/// <summary>The relay WebSocket of one support session (same wire protocol as the Windows screen helper).</summary>
internal sealed class LinuxSupportConnection(SupportBootstrap bootstrap) : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly HttpMessageInvoker transport = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
    private readonly SemaphoreSlim sending = new(1, 1);
    public bool Connected => socket.State == WebSocketState.Open;
    public async Task ConnectAsync(CancellationToken ct)
    {
        socket.Options.AddSubProtocol("rmm-support");
        socket.Options.SetRequestHeader("Authorization", "Bearer " + bootstrap.Grant.Credential);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        await socket.ConnectAsync(bootstrap.Validate(DateTimeOffset.UtcNow), transport, ct);
    }
    public Task SendJsonAsync(object value, CancellationToken ct) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, SupportBootstrap.Json), WebSocketMessageType.Text, ct);
    public Task SendFrameAsync(byte[] frame, CancellationToken ct)
    {
        if (frame.Length is < 14 or > 1024 * 1024 || !frame.AsSpan(0, 4).SequenceEqual("RMF1"u8)) throw new InvalidDataException("Invalid support frame.");
        return SendAsync(frame, WebSocketMessageType.Binary, ct);
    }
    private async Task SendAsync(byte[] bytes, WebSocketMessageType type, CancellationToken ct)
    {
        await sending.WaitAsync(ct);
        try { await socket.SendAsync(bytes.AsMemory(), type, true, ct); }
        finally { sending.Release(); }
    }
    public async Task ReceiveAsync(Func<JsonElement, Task> onMessage, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (received.MessageType == WebSocketMessageType.Close) return;
                if (received.MessageType != WebSocketMessageType.Text || message.Length + received.Count > 16384) throw new InvalidDataException("Invalid support relay message.");
                message.Write(buffer, 0, received.Count);
            } while (!received.EndOfMessage);
            using var document = JsonDocument.Parse(message.ToArray());
            await onMessage(document.RootElement);
        }
    }
    public void Abort() => socket.Abort();
    public void Dispose() { socket.Dispose(); transport.Dispose(); sending.Dispose(); }
}

/// <summary>
/// The Linux screen helper. The root service starts it with the signed-in user's X11 DISPLAY and XAUTHORITY; it talks to
/// the service over its standard input/output. One thread captures and one applies input (each with its own X
/// connection). The user's desktop is shown only after the notice on it approves (relayed by the service), unless the
/// administrator turned off both the notice and the indicator. Ctrl+Alt+Shift+F12 at the computer ends the session.
/// </summary>
internal sealed class LinuxSupportEngine(SupportBootstrap bootstrap, StreamReader servicePipe, StreamWriter serviceWriter, string loginSession) : IDisposable
{
    private readonly LinuxSupportConnection connection = new(bootstrap);
    private readonly XThread captureThread = new("Screen capture");
    private readonly XThread inputThread = new("Remote input");
    private readonly LinuxFrameEncoder encoder = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim serviceWriting = new(1, 1);
    private readonly object displayLock = new();
    private readonly object flowLock = new();
    private LinuxInput? input;
    private X11.Monitor selected = new("screen", 0, 0, 0, 0, true);
    private string displaysSignature = "";
    private volatile string serverStatus = "requested";
    private volatile bool controllerConnected;
    private int consentState;
    private bool ServerConsentSent => Volatile.Read(ref consentState) != 0;
    private volatile bool userConsented;
    private volatile bool controlAllowed;
    private volatile bool pausedRemote;
    private volatile bool forceKeyframe = true;
    private volatile bool switchingDisplay;
    private volatile int noticePid;
    private bool sawController;
    private int ending;
    private uint lastSentSeq, lastAckedSeq;
    private long lastSendTick;
    private long lastSessionCheck;
    private bool sessionActive = true;

    private bool NoticeRequired => bootstrap.Grant.ApprovalRequired || bootstrap.Grant.ShowSessionDetails;

    public async Task RunAsync()
    {
        userConsented = bootstrap.NoNotice;
        controlAllowed = bootstrap.Grant.RequestedControl;
        input = new LinuxInput(() => { lock (displayLock) return selected; }, () => noticePid);
        var monitors = await captureThread.RunAsync(() => { X11.InstallErrorHandlers(); return X11.Monitors(captureThread.Display); });
        var inputReady = await inputThread.RunAsync(() => LinuxInput.Available(inputThread.Display));
        if (monitors.Count == 0) return;
        if (!inputReady) controlAllowed = false;
        var primary = monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];
        lock (displayLock) { selected = primary; displaysSignature = Signature(monitors); }
        var service = WatchServiceAsync();
        var hotkey = WatchHotkeyAsync();
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await connection.ConnectAsync(timeout.Token);
            }
            // Linux has no secure attention sequence: the console never offers Ctrl+Alt+Delete for this session.
            await SafeSendAsync(new { type = "capabilities", secureAttention = false, secureDesktop = false, deltaFrames = true });
            await AdvertiseAsync(monitors);
            _ = CaptureLoopAsync();
            await connection.ReceiveAsync(OnRelayMessageAsync, lifetime.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        finally { await StopAsync("relay_disconnected"); }
        await Task.WhenAny(Task.WhenAll(service, hotkey), Task.Delay(2000));
    }

    private static string Signature(IReadOnlyList<X11.Monitor> monitors) =>
        string.Join("|", monitors.OrderBy(monitor => monitor.Id, StringComparer.Ordinal).Select(monitor => $"{monitor.Id}:{monitor.X},{monitor.Y},{monitor.Width},{monitor.Height}"));

    private Task AdvertiseAsync(IReadOnlyList<X11.Monitor> monitors) => SafeSendAsync(new
    {
        type = "displays",
        displays = monitors.Take(16).Select((monitor, index) => new
        { id = monitor.Id, name = "Display " + (index + 1) + (monitor.IsPrimary ? " (primary)" : ""), width = monitor.Width, height = monitor.Height, isPrimary = monitor.IsPrimary }).ToArray()
    });

    private Task SendDisplayAsync()
    {
        X11.Monitor monitor;
        lock (displayLock) monitor = selected;
        return SafeSendAsync(new { type = "display", id = monitor.Id, width = monitor.Width, height = monitor.Height });
    }

    private async Task OnRelayMessageAsync(JsonElement message)
    {
        if (!message.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String) throw new InvalidDataException("Invalid relay message.");
        switch (typeValue.GetString())
        {
            case "state":
            {
                if (!message.TryGetProperty("session", out var session) || !session.TryGetProperty("status", out var state) || state.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Invalid support state.");
                var connected = message.TryGetProperty("controllerConnected", out var ready) && ready.ValueKind == JsonValueKind.True;
                if (!connected && sawController) { await StopAsync("controller_disconnected"); return; }
                sawController |= connected;
                var status = state.GetString()!;
                if (status is "stopped" or "expired" or "declined" or "failed") { await StopAsync("session_ended"); return; }
                serverStatus = status;
                if (connected != controllerConnected)
                {
                    controllerConnected = connected;
                    await WriteServiceAsync(new { type = "controller", connected });
                }
                await TrySendInitialConsentAsync();
                return;
            }
            case "input":
            {
                if (!Allowed(control: true)) return;
                var value = SupportInput.Parse(message);
                _ = inputThread.RunAsync(() =>
                {
                    try { input!.Apply(inputThread.Display, value); }
                    catch (InvalidDataException) { }
                    return true;
                });
                return;
            }
            case "stop": await StopAsync("operator_ended"); return;
            case "selectDisplay":
                if (!message.TryGetProperty("displayId", out var displayId) || displayId.ValueKind != JsonValueKind.String || displayId.GetString()!.Length > 100)
                    throw new InvalidDataException("Invalid display selection.");
                await SelectDisplayAsync(displayId.GetString()!);
                return;
            case "secureAttention":
                if (!message.TryGetProperty("requestId", out var request) || request.ValueKind != JsonValueKind.String || !Guid.TryParseExact(request.GetString(), "D", out _))
                    throw new InvalidDataException("Invalid secure-attention request.");
                // Never substituted with a key chord.
                await SafeSendAsync(new { type = "secureAttentionResult", requestId = request.GetString(), success = false, message = "not_available" });
                return;
            case "frameAck":
                if (!message.TryGetProperty("seq", out var seqValue) || !seqValue.TryGetUInt32(out var seq)) throw new InvalidDataException("Invalid frame acknowledgement.");
                lock (flowLock) if (unchecked((int)(seq - lastAckedSeq)) > 0 && unchecked((int)(lastSentSeq - seq)) >= 0) lastAckedSeq = seq;
                return;
            case "keyframe":
                lock (flowLock) lastAckedSeq = lastSentSeq;
                forceKeyframe = true;
                return;
            default: throw new InvalidDataException("Unsupported relay message.");
        }
    }

    private bool Allowed(bool control) => ending == 0 && ServerConsentSent && controllerConnected && serverStatus == "active" && !pausedRemote && !switchingDisplay &&
        DateTimeOffset.UtcNow < bootstrap.Grant.ExpiresAt && (!control || controlAllowed);

    /// <summary>Without a notice configured, the helper answers the relay's consent itself; otherwise the notice answers.</summary>
    private async Task TrySendInitialConsentAsync()
    {
        if (ServerConsentSent || serverStatus != "awaiting_consent" || !controllerConnected || ending != 0 || !bootstrap.NoNotice) return;
        if (!TryClaimConsent()) return;
        forceKeyframe = true;
        await SafeSendAsync(new { type = "consent", approved = true, control = controlAllowed, userName = bootstrap.UserName ?? "Signed-in user", decision = "unattended" });
        await SendDisplayAsync();
    }

    private async Task OnUserConsentAsync(SupportPipeMessages.Message message)
    {
        var decision = message.Text("decision");
        if (!SupportPipeMessages.Decisions.Contains(decision)) { await StopAsync("management_service_disconnected"); return; }
        if (!message.Bool("approved")) { await StopAsync("staff_declined"); return; }
        controlAllowed = controlAllowed && bootstrap.Grant.RequestedControl && message.Bool("control");
        userConsented = true;
        forceKeyframe = true;
        if (!controlAllowed) _ = inputThread.RunAsync(() => { input!.ReleaseAll(inputThread.Display); return true; });
        if (serverStatus == "awaiting_consent" && TryClaimConsent())
        {
            await SafeSendAsync(new { type = "consent", approved = true, control = controlAllowed, userName = message.Text("userName"), decision });
            await SendDisplayAsync();
        }
        else if (ServerConsentSent) await SafeSendAsync(new { type = "userConsent", approved = true, control = controlAllowed, userName = message.Text("userName"), decision });
    }

    private bool TryClaimConsent() => Interlocked.Exchange(ref consentState, 1) == 0;

    private async Task SelectDisplayAsync(string id)
    {
        if (!Allowed(control: false)) return;
        var monitor = (await captureThread.RunAsync(() => X11.Monitors(captureThread.Display))).FirstOrDefault(item => item.Id == id);
        if (monitor is null) { await StopAsync("selected_display_unavailable"); return; }
        switchingDisplay = true;
        try
        {
            await inputThread.RunAsync(() => { input!.ReleaseAll(inputThread.Display); return true; });
            await SafeSendAsync(new { type = "paused", paused = true, reason = "selecting_display" });
            lock (displayLock) selected = monitor;
            await SendDisplayAsync();
            lock (flowLock) lastAckedSeq = lastSentSeq;
            forceKeyframe = true;
            await SafeSendAsync(new { type = "paused", paused = false, reason = "display_selected" });
        }
        finally { switchingDisplay = false; }
    }

    /// <summary>Whether this login session is the one on screen (not switched away to another user or a text console).</summary>
    private bool SessionOnScreen()
    {
        var now = Environment.TickCount64;
        if (now - lastSessionCheck < 1000) return sessionActive;
        lastSessionCheck = now;
        sessionActive = LinuxDesktopSession.IsActive(loginSession);
        return sessionActive;
    }

    private sealed record Tick(SupportAccessPolicy.Step Step, IReadOnlyList<X11.Monitor>? Monitors, byte[]? Frame);

    private async Task CaptureLoopAsync()
    {
        DateTimeOffset? waitingSince = null;
        var lastNoticeRequest = DateTimeOffset.MinValue;
        var lastChange = Environment.TickCount64;
        var failures = 0;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var delay = 100;
                if (DateTimeOffset.UtcNow >= bootstrap.Grant.ExpiresAt) { await StopAsync("session_expired"); return; }
                if (!ServerConsentSent) await TrySendInitialConsentAsync();
                if (ServerConsentSent && serverStatus == "active" && controllerConnected && !switchingDisplay)
                {
                    bool canSend, heartbeat; uint seq;
                    lock (flowLock)
                    {
                        var now = Environment.TickCount64;
                        if (lastSentSeq - lastAckedSeq >= 2 && now - lastSendTick > 3000) { lastAckedSeq = lastSentSeq; forceKeyframe = true; }
                        canSend = lastSentSeq - lastAckedSeq < 2;
                        heartbeat = now - lastSendTick > 1000;
                        seq = unchecked(lastSentSeq + 1);
                    }
                    Tick tick;
                    try { tick = await captureThread.RunAsync(() => Capture(canSend, seq, heartbeat)); failures = 0; }
                    catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException)
                    {
                        forceKeyframe = true;
                        if (++failures > 150) { await StopAsync("capture_or_relay_failed"); return; }
                        await Task.Delay(100, lifetime.Token);
                        continue;
                    }
                    if (tick.Step == SupportAccessPolicy.Step.Wait)
                    {
                        waitingSince ??= DateTimeOffset.UtcNow;
                        await SetPausedAsync(true, "desktop_unavailable");
                        if (DateTimeOffset.UtcNow - waitingSince > TimeSpan.FromSeconds(30)) { await StopAsync("console_session_changed"); return; }
                        delay = 250;
                    }
                    else if (tick.Step == SupportAccessPolicy.Step.NeedUserConsent)
                    {
                        waitingSince = null;
                        await SetPausedAsync(true, "waiting_for_user");
                        if (DateTimeOffset.UtcNow - lastNoticeRequest > TimeSpan.FromSeconds(4))
                        {
                            lastNoticeRequest = DateTimeOffset.UtcNow;
                            await WriteServiceAsync(new { type = "needNotice" });
                        }
                        delay = 250;
                    }
                    else
                    {
                        waitingSince = null;
                        var signature = Signature(tick.Monitors!);
                        bool changed; lock (displayLock) { changed = signature != displaysSignature; displaysSignature = signature; }
                        if (changed) { await AdvertiseAsync(tick.Monitors!); await SendDisplayAsync(); forceKeyframe = true; }
                        await SetPausedAsync(false, "desktop_available");
                        if (tick.Frame is not null)
                        {
                            await connection.SendFrameAsync(tick.Frame, lifetime.Token);
                            lock (flowLock) { lastSentSeq = seq; lastSendTick = Environment.TickCount64; }
                            if (tick.Frame.Length > 14) lastChange = Environment.TickCount64;
                        }
                        var still = Environment.TickCount64 - lastChange;
                        delay = !canSend ? 10 : still < 500 ? 15 : still < 3000 ? 50 : 120;
                    }
                }
                await Task.Delay(delay, lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { await StopAsync("capture_or_relay_failed"); }
    }

    /// <summary>Runs on the capture thread. Nothing of the user's desktop is read before consent (or the no-notice policy).</summary>
    private Tick Capture(bool canSend, uint seq, bool heartbeat)
    {
        if (!SessionOnScreen()) return new Tick(SupportAccessPolicy.Step.Wait, null, null);
        if (!userConsented) return new Tick(SupportAccessPolicy.Step.NeedUserConsent, null, null);
        var display = captureThread.Display;
        var monitors = X11.Monitors(display);
        if (monitors.Count == 0) return new Tick(SupportAccessPolicy.Step.Wait, null, null);
        X11.Monitor monitor;
        lock (displayLock)
        {
            monitor = monitors.FirstOrDefault(item => item.Id == selected.Id) ?? monitors.FirstOrDefault(item => item.IsPrimary) ?? monitors[0];
            selected = monitor;
        }
        byte[]? frame = null;
        if (canSend)
        {
            var keyframe = forceKeyframe;
            forceKeyframe = false;
            frame = encoder.Next(display, monitor, seq, keyframe, heartbeat);
        }
        return new Tick(SupportAccessPolicy.Step.Continue, monitors, frame);
    }

    private async Task SetPausedAsync(bool paused, string reason)
    {
        if (pausedRemote == paused) return;
        pausedRemote = paused;
        if (paused)
        {
            forceKeyframe = true;
            _ = inputThread.RunAsync(() => { input!.ReleaseAll(inputThread.Display); return true; });
        }
        await SafeSendAsync(new { type = "paused", paused, reason });
    }

    private async Task WatchHotkeyAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                if (await inputThread.RunAsync(() => LinuxInput.EmergencyKeysDown(inputThread.Display))) { await StopAsync("local_emergency_hotkey"); return; }
                await Task.Delay(150, lifetime.Token);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    private async Task WatchServiceAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(8));
                var line = await SupportPipeFraming.ReadLineAsync(servicePipe, SupportPipeMessages.MaximumLine, heartbeat.Token);
                if (line is null) break;
                if (line == "SERVICE-ALIVE") continue;
                var message = SupportPipeMessages.Parse(line, SupportPipeMessages.ToEngine);
                switch (message.Type)
                {
                    case "notice": noticePid = message.Int("pid"); break;
                    case "noticeClosed":
                        noticePid = 0;
                        if (NoticeRequired) { await StopAsync("notice_closed"); return; }
                        break;
                    case "userConsent": await OnUserConsentAsync(message); break;
                    case "stop": await StopAsync(message.Text("reason")); return;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidOperationException or InvalidDataException or KeyNotFoundException) { }
        await StopAsync("management_service_disconnected");
    }

    private async Task WriteServiceAsync(object value)
    {
        try
        {
            await serviceWriting.WaitAsync(lifetime.Token);
            try { await serviceWriter.WriteLineAsync(JsonSerializer.Serialize(value, SupportBootstrap.Json).AsMemory(), lifetime.Token); }
            finally { serviceWriting.Release(); }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { await StopAsync("management_service_disconnected"); }
    }

    private async Task SafeSendAsync(object value)
    {
        try { if (connection.Connected) await connection.SendJsonAsync(value, lifetime.Token); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { await StopAsync("relay_send_failed"); }
    }

    private async Task StopAsync(string reason)
    {
        if (Interlocked.Exchange(ref ending, 1) != 0) return;
        try { await inputThread.RunAsync(() => { input?.ReleaseAll(inputThread.Display); return true; }).WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            if (connection.Connected) await connection.SendJsonAsync(new { type = "stop", reason }, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        lifetime.Cancel(); connection.Abort();
    }

    public void Dispose()
    {
        lifetime.Cancel(); connection.Abort();
        captureThread.Dispose(); inputThread.Dispose(); connection.Dispose(); serviceWriting.Dispose(); lifetime.Dispose();
    }
}
