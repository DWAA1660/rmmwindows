using System.Runtime.InteropServices;
using System.Text.Json;
using LibraryRmm.Support;

namespace LibraryRmm.Agent.LinuxDesktop;

/// <summary>Login-session facts from systemd-logind (works for root and for the session's own user).</summary>
internal static class LinuxDesktopSession
{
    private static (bool Active, bool Locked)? Read(string session)
    {
        if (session.Length is 0 or > 32 || !session.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) return null;
        var loginctl = LinuxNative.FindTool("loginctl");
        if (loginctl is null) return null;
        try
        {
            var (code, output) = LinuxNative.RunTool(loginctl, ["show-session", session, "--no-pager", "-p", "Active", "-p", "LockedHint", "-p", "State"], 3000);
            if (code != 0) return null;
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return (lines.Contains("Active=yes") && !lines.Contains("State=closing"), lines.Contains("LockedHint=yes"));
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>The session exists and is the one on screen (not switched away).</summary>
    public static bool IsActive(string session) => Read(session) is { Active: true };

    /// <summary>On screen and not locked: the only state in which the notice's countdown may run.</summary>
    public static bool Visible(string session) => Read(session) is { Active: true, Locked: false };
}

/// <summary>
/// The notice on the signed-in user's own desktop (runs as that user, GTK 3). It shows the configured approve/decline form
/// with its countdown, then the persistent sharing indicator with the Ctrl+Alt+Shift+F12 shortcut (which the screen
/// helper watches). It never captures the screen, sends input or connects to the network: its decisions go to the
/// service over standard input/output, which relays them to the screen helper. Closing or declining before approval
/// refuses the request; closing the indicator ends sharing.
/// </summary>
internal static class LinuxNotice
{
    private const string Gtk = "libgtk-3.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Gdk = "libgdk-3.so.0";

    private static SupportNoticeBootstrap notice = null!;
    private static StreamReader servicePipe = null!;
    private static StreamWriter serviceWriter = null!;
    private static SupportPermissionGate permission = null!;
    private static readonly object writing = new();
    private static readonly CancellationTokenSource lifetime = new();
    private static string loginSession = "";
    private static volatile bool controllerConnected;
    private static volatile bool desktopVisible;
    private static volatile bool serviceGone;
    private static DateTimeOffset? noticeStarted;
    private static bool approved;
    private static int ending;
    private static IntPtr window, heading, description, status, allowControl, approve, decline, buttons;

    public static unsafe int Run(SupportNoticeBootstrap bootstrap, StreamReader reader, StreamWriter writer, string session)
    {
        notice = bootstrap; servicePipe = reader; serviceWriter = writer; loginSession = session;
        permission = new SupportPermissionGate(notice, () => DateTimeOffset.UtcNow, () => desktopVisible, () => controllerConnected);
        if (!gtk_init_check(IntPtr.Zero, IntPtr.Zero)) { Stop("staff_closed"); return 7; }
        _ = Task.Run(WatchServiceAsync);
        _ = Task.Run(WatchDesktopAsync);
        Build();
        g_timeout_add(250, (IntPtr)(delegate* unmanaged<IntPtr, int>)&OnTick, IntPtr.Zero);
        gtk_main();
        lifetime.Cancel();
        return 0;
    }

    private static unsafe void Build()
    {
        window = gtk_window_new(0);
        gtk_window_set_title(window, "Park County Library — IT support");
        gtk_window_set_keep_above(window, true);
        gtk_window_stick(window);
        gtk_window_set_resizable(window, false);
        gtk_window_set_position(window, 1);
        gtk_window_set_default_size(window, 640, -1);
        gtk_container_set_border_width(window, 18);
        Connect(window, "delete-event", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)&OnDelete);
        var box = gtk_box_new(1, 10);
        heading = Label(); description = Label(); status = Label();
        gtk_container_add(box, heading); gtk_container_add(box, description); gtk_container_add(box, status);
        allowControl = gtk_check_button_new_with_label("Allow mouse and keyboard control");
        gtk_toggle_button_set_active(allowControl, notice.RequestedControl);
        gtk_container_add(box, allowControl);
        buttons = gtk_box_new(0, 10);
        approve = gtk_button_new_with_label("Approve now");
        decline = gtk_button_new_with_label("Decline");
        gtk_widget_set_sensitive(approve, false);
        Connect(approve, "clicked", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, void>)&OnApprove);
        Connect(decline, "clicked", (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, void>)&OnDecline);
        gtk_box_pack_end(buttons, decline, false, false, 0);
        gtk_box_pack_end(buttons, approve, false, false, 0);
        gtk_container_add(box, buttons);
        gtk_container_add(window, box);

        Markup(heading, $"<span size='x-large' weight='bold'>{Escape(notice.OperatorName)} requests remote support</span>");
        Text(description, "Library IT will see your screens" + (notice.RequestedControl ? " and may move your mouse and use your keyboard" : "") +
            $". Sharing begins after approval or {notice.ApprovalSeconds} seconds unless you Decline. " +
            (notice.ShowSessionDetails ? "Close this notice to decline." : "THIS NOTICE THEN CLOSES; SHARING CONTINUES WITH NO ICON OR BANNER. End any time: Ctrl+Alt+Shift+F12."));
        Markup(status, "<b>Connecting to the identified operator — no sharing yet.</b>");
        gtk_widget_show_all(window);
        if (!notice.RequestedControl) gtk_widget_hide(allowControl);
        if (!notice.ApprovalRequired) ConfigureIndicator();
    }

    private static IntPtr Label()
    {
        var label = gtk_label_new("");
        gtk_label_set_line_wrap(label, true);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_max_width_chars(label, 70);
        return label;
    }
    private static void Text(IntPtr label, string text) => gtk_label_set_text(label, text);
    private static void Markup(IntPtr label, string markup) => gtk_label_set_markup(label, markup);
    private static string Escape(string text)
    {
        var pointer = g_markup_escape_text(text, -1);
        try { return Marshal.PtrToStringUTF8(pointer) ?? ""; } finally { g_free(pointer); }
    }
    private static void Connect(IntPtr instance, string signal, IntPtr handler) => g_signal_connect_data(instance, signal, handler, IntPtr.Zero, IntPtr.Zero, 0);

    [UnmanagedCallersOnly]
    private static int OnTick(IntPtr data)
    {
        try { return Tick() ? 1 : 0; }
        catch (Exception) { Stop("staff_closed"); return 0; }
    }

    private static bool Tick()
    {
        if (ending != 0 || serviceGone) { Quit(); return false; }
        if (DateTimeOffset.UtcNow >= notice.ExpiresAt || permission.IsEnded) { Stop("session_expired"); return false; }
        if (approved || !controllerConnected) return true;
        if (!noticeStarted.HasValue)
        {
            if (!permission.BeginLocalAccessPolicy()) { Markup(status, "<b>Waiting for this desktop to be on screen and unlocked — no sharing yet.</b>"); return true; }
            noticeStarted = DateTimeOffset.UtcNow;
            gtk_widget_set_sensitive(approve, true);
        }
        if (!notice.ApprovalRequired) { Decide("unattended"); return true; }
        var seconds = Math.Max(0, notice.ApprovalSeconds - (int)(DateTimeOffset.UtcNow - noticeStarted.Value).TotalSeconds);
        Markup(status, $"<b>Sharing starts in {seconds} seconds unless you choose Decline.</b>");
        if (seconds == 0) Decide("automatic");
        return true;
    }

    [UnmanagedCallersOnly] private static void OnApprove(IntPtr widget, IntPtr data) { try { Decide("manual"); } catch (Exception) { Stop("staff_closed"); } }
    [UnmanagedCallersOnly] private static void OnDecline(IntPtr widget, IntPtr data) { try { Stop("staff_declined"); } catch (Exception) { Quit(); } }
    [UnmanagedCallersOnly]
    private static int OnDelete(IntPtr widget, IntPtr evt, IntPtr data)
    {
        // Keep the window; ending the session closes it.
        try { if (ending == 0) Stop(approved ? "staff_closed" : "staff_declined"); } catch (Exception) { Quit(); }
        return 1;
    }

    private static void Decide(string decision)
    {
        if (approved || ending != 0 || !controllerConnected) return;
        var control = gtk_toggle_button_get_active(allowControl);
        var accepted = decision switch
        {
            "manual" => permission.ApproveLocally(control),
            "automatic" => permission.ApproveAfterVisibleCountdown(control),
            "unattended" => permission.ApproveImmediatePolicy(control),
            _ => false
        };
        if (!accepted) return;
        approved = true;
        ConfigureIndicator();
        Write(new { type = "consent", approved = true, control = permission.HasControl, decision });
    }

    private static void ConfigureIndicator()
    {
        if (approved && !notice.ShowSessionDetails) { gtk_widget_hide(window); return; }
        gtk_widget_hide(buttons); gtk_widget_hide(allowControl);
        gtk_window_set_decorated(window, false);
        gtk_container_set_border_width(window, 10);
        Markup(heading, approved ? "<span size='large' weight='bold'>LIBRARY IT IS SHARING YOUR SCREEN</span>" : "<span size='large' weight='bold'>LIBRARY IT REMOTE SUPPORT — CONNECTING</span>");
        Text(description, notice.OperatorName + (approved ? permission.HasControl ? " — mouse and keyboard enabled" : " — view only" : " — waiting for the operator"));
        Markup(status, "<b>End locally at any time: Ctrl + Alt + Shift + F12</b>");
        gtk_window_resize(window, 640, 1);
        var width = gdk_screen_width();
        gtk_window_move(window, Math.Max(0, (width - 640) / 2), 5);
    }

    private static async Task WatchServiceAsync()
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
                var message = SupportPipeMessages.Parse(line, SupportPipeMessages.ToNotice);
                if (message.Type == "controller") controllerConnected = message.Bool("connected");
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or JsonException or InvalidDataException or InvalidOperationException) { }
        // The service or screen helper ended the session (or the service stopped). The next tick closes the window.
        permission.End();
        serviceGone = true;
    }

    private static async Task WatchDesktopAsync()
    {
        while (!lifetime.IsCancellationRequested)
        {
            desktopVisible = LinuxDesktopSession.Visible(loginSession);
            try { await Task.Delay(1000, lifetime.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private static void Write(object value)
    {
        try { lock (writing) serviceWriter.WriteLine(JsonSerializer.Serialize(value, SupportBootstrap.Json)); }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException) { permission.End(); serviceGone = true; }
    }

    private static void Stop(string reason)
    {
        if (Interlocked.Exchange(ref ending, 1) != 0) return;
        permission.End();
        Write(new { type = "stop", reason });
        Quit();
    }

    private static int quit;
    private static void Quit()
    {
        Interlocked.Exchange(ref ending, 1);
        permission.End();
        lifetime.Cancel();
        if (Interlocked.Exchange(ref quit, 1) == 0 && window != IntPtr.Zero) gtk_main_quit();
    }

    [DllImport(Gtk)] private static extern bool gtk_init_check(IntPtr argc, IntPtr argv);
    [DllImport(Gtk)] private static extern void gtk_main();
    [DllImport(Gtk)] private static extern void gtk_main_quit();
    [DllImport(Gtk)] private static extern IntPtr gtk_window_new(int type);
    [DllImport(Gtk)] private static extern void gtk_window_set_title(IntPtr window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Gtk)] private static extern void gtk_window_set_keep_above(IntPtr window, bool setting);
    [DllImport(Gtk)] private static extern void gtk_window_stick(IntPtr window);
    [DllImport(Gtk)] private static extern void gtk_window_set_resizable(IntPtr window, bool resizable);
    [DllImport(Gtk)] private static extern void gtk_window_set_position(IntPtr window, int position);
    [DllImport(Gtk)] private static extern void gtk_window_set_default_size(IntPtr window, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_window_set_decorated(IntPtr window, bool setting);
    [DllImport(Gtk)] private static extern void gtk_window_resize(IntPtr window, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_window_move(IntPtr window, int x, int y);
    [DllImport(Gtk)] private static extern void gtk_container_set_border_width(IntPtr container, uint width);
    [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr container, IntPtr widget);
    [DllImport(Gtk)] private static extern IntPtr gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk)] private static extern void gtk_box_pack_end(IntPtr box, IntPtr child, bool expand, bool fill, uint padding);
    [DllImport(Gtk)] private static extern IntPtr gtk_label_new([MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_text(IntPtr label, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Gtk)] private static extern void gtk_label_set_markup(IntPtr label, [MarshalAs(UnmanagedType.LPUTF8Str)] string markup);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap(IntPtr label, bool wrap);
    [DllImport(Gtk)] private static extern void gtk_label_set_xalign(IntPtr label, float xalign);
    [DllImport(Gtk)] private static extern void gtk_label_set_max_width_chars(IntPtr label, int chars);
    [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk)] private static extern IntPtr gtk_check_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Gtk)] private static extern bool gtk_toggle_button_get_active(IntPtr button);
    [DllImport(Gtk)] private static extern void gtk_toggle_button_set_active(IntPtr button, bool active);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, bool sensitive);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_hide(IntPtr widget);
    [DllImport(Gdk)] private static extern int gdk_screen_width();
    [DllImport(GLib)] private static extern uint g_timeout_add(uint interval, IntPtr function, IntPtr data);
    [DllImport(GLib)] private static extern IntPtr g_markup_escape_text([MarshalAs(UnmanagedType.LPUTF8Str)] string text, nint length);
    [DllImport(GLib)] private static extern void g_free(IntPtr memory);
    [DllImport(GObject)] private static extern ulong g_signal_connect_data(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, IntPtr handler, IntPtr data, IntPtr destroy, int flags);
}
