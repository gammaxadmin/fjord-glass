// TelegramFjordGlass — macOS-style glass for Telegram Desktop on Windows.
// v2 "mac layout": event-driven window tracking (no ghost while dragging),
// unified title strip with traffic lights + "Chats" title, the main-menu
// (hamburger) moved to the bottom of the folder rail as a Settings button.
// v3.6: folders lifted right under the traffic lights (like Telegram for
// macOS), more of the wallpaper through the glass, help applying the theme.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("TelegramFjordGlass")]
[assembly: System.Reflection.AssemblyVersion("3.8.1.0")]

internal sealed class GlassSession : ApplicationContext
{
	internal const string Version = "3.8.1";
	internal const string MutexName = "Local\\TelegramFjordGlass.1";
	internal const string StopName = "Local\\TelegramFjordGlass.Stop.1";
	internal static readonly string StateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TelegramFjordGlass");

	private readonly EventWaitHandle stop;
	private readonly DesktopFrost frost = new DesktopFrost();
	private readonly GlassPane pane;
	private readonly SectionEdges edges;
	private readonly RailLift lift;
	private readonly TabBar tabs;
	private readonly GapGrips gaps;
	private readonly TitleBand band;
	private readonly MacButtons lights;
	private readonly MenuButton gear;
	private readonly CaptionGuard guard;
	private readonly HeaderGrip grip;
	private readonly DragStrip topGrip;
	private readonly DragStrip midGrip;
	private readonly ResizeHandles handles;
	private readonly WinEvents events;
	private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
	private readonly System.Windows.Forms.Timer liftTimer = new System.Windows.Forms.Timer();
	private readonly Stopwatch clock = Stopwatch.StartNew();
	private long themeAssistUntil;
	private long themeAssistNext;
	private bool slateSeen;
	private bool liftOff;
	private bool tabsOff;
	private long settingsProbeAt;
	private int settingsProbeBefore = -1;
	private Point settingsProbePoint;
	private string lastState = "";

	private IntPtr window;
	private int pid;
	private long discoverAfter;
	private long wallpaperAfter;
	private long retryAfter;
	private bool transparency = true;
	private string state;
	private bool sizing;
	private long sizingEnded = -100000;
	private bool updatePending;
	private string roundKey = "";
	private Padding borders;
	private bool bordersKnown;
	private uint bordersDpi;
	private long noSlotSince;
	private long stripAllowedAt;
	private long optionsAt;
	private long updateAt;
	private bool keepTitleBar;
	private long menuProbeAt;
	private int menuProbeBefore;
	private Point menuProbePoint;
	private Point menuClickPoint;

	internal GlassSession(EventWaitHandle signal)
	{
		stop = signal;
		pane = new GlassPane(frost);
		edges = new SectionEdges();
		lift = new RailLift(frost);
		tabs = new TabBar(this, frost);
		gaps = new GapGrips();
		band = new TitleBand(frost);
		lights = new MacButtons();
		gear = new MenuButton(this);
		guard = new CaptionGuard();
		grip = new HeaderGrip();
		topGrip = new DragStrip();
		midGrip = new DragStrip();
		handles = new ResizeHandles();
		IntPtr created = pane.Handle;
		created = lift.Handle;
		created = tabs.Handle;
		Native.LoadOpacity();
		themeAssistUntil = ThemeAssist.Window(clock.ElapsedMilliseconds);
		Diagnostics.Clean();
		events = new WinEvents(OnWinEvent);
		events.Start();
		timer.Interval = 100;
		timer.Tick += OnTick;
		timer.Start();
		liftTimer.Interval = 40;
		liftTimer.Tick += delegate
		{
			if (sizing || liftOff) return;
			try { lift.Tick(); }
			catch (Exception ex) { liftOff = true; lift.Park(); Program.Crash("rail lift tick", ex); }
		};
		liftTimer.Start();
		SystemEvents.SessionEnding += OnSessionEnding;
	}

	internal IntPtr Window { get { return window; } }

	internal static void Starting()
	{
		try
		{
			Directory.CreateDirectory(StateDir);
			File.WriteAllText(Path.Combine(StateDir, "status.txt"), DateTime.Now.ToString("s") + " Starting v" + Version + Environment.NewLine);
		}
		catch (Exception) { }
	}

	internal static IntPtr FindTelegram(out int id)
	{
		id = 0;
		int sessionId;
		using (Process current = Process.GetCurrentProcess())
		{
			sessionId = current.SessionId;
		}
		IntPtr result = IntPtr.Zero;
		Process[] processes = Process.GetProcessesByName("Telegram");
		try
		{
			foreach (Process p in processes)
			{
				try
				{
					if (p.SessionId != sessionId) continue;
					IntPtr main = p.MainWindowHandle;
					if (!Native.FitsMainWindow(main, p.Id)) continue;
					string product = p.MainModule.FileVersionInfo.ProductName;
					if (string.Equals(product, "Telegram Desktop", StringComparison.OrdinalIgnoreCase))
					{
						id = p.Id;
						result = main;
						break;
					}
				}
				catch (Win32Exception) { }
				catch (InvalidOperationException) { }
			}
		}
		finally
		{
			foreach (Process p in processes) p.Dispose();
		}
		return result;
	}

	private void Report(string message)
	{
		if (message == state) return;
		state = message;
		try
		{
			Directory.CreateDirectory(StateDir);
			File.WriteAllText(Path.Combine(StateDir, "status.txt"), DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}

	private void Detach()
	{
		handles.Park();
		midGrip.Park();
		topGrip.Park();
		grip.Park();
		lights.Forget();
		guard.Park();
		gear.Park();
		lights.Park();
		band.Park();
		edges.Park();
		lift.Park();
		tabs.Park();
		gaps.Park();
		Native.Restore(window);
		pane.Park();
	}

	private void OnSessionEnding(object sender, SessionEndingEventArgs args)
	{
		ExitThread();
	}

	private void OnWinEvent(uint ev, IntPtr hwnd, int idObject, int idChild)
	{
		if (ev == WinEvents.Foreground)
		{
			RequestUpdate();
			return;
		}
		if (window == IntPtr.Zero || hwnd != window) return;
		switch (ev)
		{
			case WinEvents.MoveSizeStart:
				sizing = true;
				break;
			case WinEvents.MoveSizeEnd:
				sizing = false;
				sizingEnded = clock.ElapsedMilliseconds;
				edges.RescanSoon(clock.ElapsedMilliseconds);
				break;
			case WinEvents.MinimizeStart:
			case WinEvents.MinimizeEnd:
			case WinEvents.Show:
			case WinEvents.Hide:
				break;
			case WinEvents.LocationChange:
				if (idObject != 0) return;
				break;
			default:
				return;
		}
		RequestUpdate();
	}

	private void RequestUpdate()
	{
		if (updatePending || !pane.IsHandleCreated) return;
		updatePending = true;
		pane.BeginInvoke(new MethodInvoker(delegate
		{
			updatePending = false;
			SafeUpdate();
		}));
	}

	private void OnTick(object sender, EventArgs e)
	{
		if (stop.WaitOne(0))
		{
			ExitThread();
			return;
		}
		SafeUpdate();
		CheckMenuProbe();
		CheckSettingsProbe();
		AssistTheme();
		long tick = clock.ElapsedMilliseconds;
		if (tick >= updateAt)
		{
			updateAt = tick + 2000;
			if (GlassInstall.MaybeSelfUpdate()) Report("Installing an update...");
		}
		Diagnostics.MaybeSnapshot(window, pid, edges, clock.ElapsedMilliseconds);
	}

	private void SafeUpdate()
	{
		try
		{
			UpdateGlass();
		}
		catch (Exception ex)
		{
			Detach();
			retryAfter = clock.ElapsedMilliseconds + 5000;
			Report("Glass paused: " + ex.GetType().Name + " " + ex.Message);
		}
	}

	private void UpdateGlass()
	{
		long now = clock.ElapsedMilliseconds;
		if (now < retryAfter) return;
		if (now >= wallpaperAfter)
		{
			wallpaperAfter = now + 20000;
			transparency = Convert.ToInt32(Registry.GetValue("HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", "EnableTransparency", 1)) != 0;
			if (transparency && frost.Refresh())
			{
				if (pane.IsHandleCreated) pane.Invalidate();
				band.Invalidate();
			}
		}
		if (!Native.FitsMainWindow(window, pid))
		{
			Detach();
			window = IntPtr.Zero;
			if (now < discoverAfter) return;
			discoverAfter = now + 1200;
			window = FindTelegram(out pid);
			roundKey = "";
			if (window == IntPtr.Zero)
			{
				Report("Ready; waiting for a Telegram Desktop window.");
				return;
			}
			events.Watch(pid);
		}
		if (!transparency || SystemInformation.HighContrast || frost.Displays.Count == 0)
		{
			Detach();
			Report("Native theme active; wallpaper glass unavailable or system transparency disabled.");
			return;
		}
		if (!Native.IsWindowVisible(window) || Native.IsIconic(window) || Native.Cloaked(window))
		{
			Detach();
			Report("Ready; Telegram is hidden or minimized.");
			return;
		}
		Rectangle rect = FrameOf(window);
		if (rect.Width <= 1 || rect.Height <= 1 || !frost.Displays.Any(d => d.Bounds.IntersectsWith(rect)))
		{
			Detach();
			Report("Ready; Telegram is off screen.");
			return;
		}
		bool frameless = Native.CaptionStripped(window);
		bool zoomed = Native.IsZoomed(window);
		float dpiScale = Math.Max(0.75f, Native.GetDpiForWindow(window) / 96f);
		int corner = zoomed ? 0 : (int)Math.Round((frameless ? 24f : 8f) * dpiScale);
		ApplyRounding(frameless && !zoomed, rect, corner);
		string detail = null;
		if (!pane.Place(window, rect, corner) || !Native.ApplyTo(window, out detail))
		{
			Detach();
			retryAfter = now + 5000;
			Report("Native theme active; unable to place wallpaper glass. " + (detail ?? "Position unavailable."));
			return;
		}
		bool live = sizing || now - sizingEnded < 120;
		IntPtr tg = window;
		edges.Follow(window, rect, now, live, frameless, corner, l =>
		{
			IntPtr under = tg;
			if (!liftOff)
			{
				try { under = lift.Follow(tg, rect, l, tg); }
				catch (Exception ex)
				{
					// The lifted rail is an extra: on trouble turn it off, keep the rest.
					liftOff = true;
					if (l != null) l.Lifted = false;
					try { lift.Park(); } catch (Exception) { }
					Program.Crash("rail lift", ex);
					under = tg;
				}
			}
			if (!tabsOff)
			{
				try { under = tabs.Follow(tg, rect, l, under); }
				catch (Exception ex)
				{
					tabsOff = true;
					if (l != null) l.TabTop = 0;
					try { tabs.Park(); } catch (Exception) { }
					Program.Crash("tab bar", ex);
				}
			}
			return under;
		});
		SectionLayout layout = edges.Current;
		LogState(layout, now);
		if (ManageCaption(layout, now))
		{
			// The frame just changed shape; start over on the next update.
			lift.Park();
			tabs.Park();
			gaps.Park();
			band.Park();
			lights.Park();
			guard.Park();
			grip.Park();
			topGrip.Park();
			gear.Park();
			edges.Reset();
			RequestUpdate();
			return;
		}
		if (layout != null) layout.Frameless = Native.CaptionStripped(window) && !layout.HasStrip;
		IntPtr below = edges.IsShown ? edges.Handle : (tabs.IsShown ? tabs.Handle : (lift.IsShown ? lift.Handle : window));
		below = band.Follow(rect, layout, below);
		below = lights.Follow(window, rect, layout, below, Native.ForegroundIs(pid));
		below = guard.Follow(window, rect, layout, below, sizing);
		below = grip.Follow(window, rect, layout, below);
		below = midGrip.Follow(window, rect, layout == null ? Rectangle.Empty : layout.HeaderDrag(rect.Width), below);
		Rectangle topArea = Rectangle.Empty;
		if (layout != null && layout.Frameless)
		{
			int zone = Math.Max((int)(18f * layout.Scale), corner + 4);
			topArea = Rectangle.FromLTRB(zone, 2, rect.Width - zone, layout.Top + (int)(3f * layout.Scale));
		}
		below = topGrip.Follow(window, rect, topArea, below);
		below = gaps.Follow(window, rect, layout == null ? null : layout.Gaps(rect.Size), below);
		below = handles.Follow(window, rect, frameless && !zoomed && corner > 0, corner, dpiScale, below);
		gear.Follow(rect, layout, below);
		if (layout != null && !layout.StripOnly && layout.Dim >= 0.999f) slateSeen = layout.IsSlate;
		Report("Active; Telegram PID " + pid + "; wallpaper displays " + frost.Displays.Count + "; opacity " + Native.GlassAlpha + "/255; mac layout " + (layout == null ? "waiting" : layout.StripOnly ? "title only" : "full") + (layout != null && layout.Lifted ? ", folders lifted" : "") + "; theme " + (slateSeen ? "Fjord Slate" : "own") + (themeAssistUntil > now ? " (waiting for Choose from file)" : "") + ".");
	}

	// The visible frame. Once Telegram is clipped to a region DWM may report the
	// whole window rectangle, so reuse the border sizes measured before that.
	private Rectangle FrameOf(IntPtr w)
	{
		Rectangle dwm = Native.Frame(w);
		Native.Rect wr;
		if (!Native.GetWindowRect(w, out wr)) return dwm;
		Rectangle win = wr.ToRectangle();
		uint dpi = Native.GetDpiForWindow(w);
		if (roundKey.Length == 0)
		{
			Padding b = new Padding(dwm.Left - win.Left, dwm.Top - win.Top, win.Right - dwm.Right, win.Bottom - dwm.Bottom);
			if (!dwm.IsEmpty && b.Left >= 0 && b.Top >= 0 && b.Right >= 0 && b.Bottom >= 0 && b.Left <= 32 && b.Top <= 32 && b.Right <= 32 && b.Bottom <= 32)
			{
				borders = b;
				bordersKnown = true;
				bordersDpi = dpi;
			}
			return dwm;
		}
		if (!bordersKnown || dpi != bordersDpi)
		{
			Native.Unround(w);
			roundKey = "";
			return Native.Frame(w);
		}
		return Rectangle.FromLTRB(win.Left + borders.Left, win.Top + borders.Top, win.Right - borders.Right, win.Bottom - borders.Bottom);
	}

	private long regionCheckAt;

	private void ApplyRounding(bool on, Rectangle frame, int radius)
	{
		string key = on ? frame.Size + "|" + radius : "";
		if (on && key == roundKey && clock.ElapsedMilliseconds >= regionCheckAt)
		{
			regionCheckAt = clock.ElapsedMilliseconds + 1000;
			if (!Native.HasRegion(window)) roundKey = "lost";
		}
		if (key == roundKey) return;
		if (on) Native.RoundWindow(window, frame, radius);
		else Native.Unround(window);
		roundKey = key;
	}

	// Removes the Windows caption once the mac layout is confirmed (lights can
	// take the hamburger slot); puts it back if that layout goes away.
	private bool ManageCaption(SectionLayout layout, long now)
	{
		if (now >= optionsAt)
		{
			optionsAt = now + 2000;
			keepTitleBar = File.Exists(Path.Combine(GlassSession.StateDir, "keep-titlebar"));
			if (Native.LoadOpacity()) band.Invalidate();
			if (themeAssistUntil == 0 && !slateSeen) themeAssistUntil = ThemeAssist.Window(now);
		}
		bool stripped = Native.CaptionStripped(window);
		if (!stripped)
		{
			noSlotSince = 0;
			if (keepTitleBar || sizing || now < stripAllowedAt || layout == null || layout.StripOnly || layout.Modal || !layout.HasStrip || !layout.ShowsSettings) return false;
			return Native.StripCaption(window);
		}
		bool slot = layout != null && ((!layout.StripOnly && layout.ShowsSettings) || (layout.StripOnly && lights.HasSlot));
		if (keepTitleBar)
		{
			Native.Unround(window);
			roundKey = "";
			Native.RestoreCaption(window);
			return true;
		}
		if (slot || sizing)
		{
			noSlotSince = 0;
			return false;
		}
		if (noSlotSince == 0)
		{
			noSlotSince = now;
			return false;
		}
		// Once the Windows title bar is gone it stays gone (it used to come back
		// after a few seconds without a confirmed layout, then vanish again): the
		// traffic lights keep a place of their own at the top-left corner.
		return false;
	}

	// A short history of layout changes, for diagnosis (events.txt).
	private void LogState(SectionLayout l, long now)
	{
		string state = l == null ? "none" : l.StripOnly ? "strip" : l.Modal ? "modal" : "full";
		if (state == lastState) return;
		lastState = state;
		try
		{
			string file = Path.Combine(StateDir, "events.txt");
			if (File.Exists(file) && new FileInfo(file).Length > 60000) File.Delete(file);
			File.AppendAllText(file, DateTime.Now.ToString("s") + " " + state + " | caption " + (Native.CaptionStripped(window) ? "off" : "on") + " | " + edges.LayoutInfo + Environment.NewLine);
		}
		catch (Exception) { }
	}

	// The tab bar under the chat list.
	internal void Tab(int which)
	{
		if (window == IntPtr.Zero) return;
		switch (which)
		{
			case TabBar.Contacts:
				Native.SetForegroundWindow(window);
				Native.SendCtrl(0x4A); // Ctrl+J: Telegram's contacts
				break;
			case TabBar.Calls:
				OpenMainMenu(); // the calls list lives in Telegram's main menu
				break;
			case TabBar.Chats:
				Native.SetForegroundWindow(window);
				break;
			case TabBar.Settings:
				OpenSettings();
				break;
		}
	}

	private void OpenSettings()
	{
		Rectangle f = FrameOf(window);
		settingsProbePoint = new Point(f.Left + f.Width / 2, f.Top + f.Height / 2);
		settingsProbeBefore = Native.SampleWindow(window, f, settingsProbePoint);
		Native.SetForegroundWindow(window);
		try
		{
			ProcessStartInfo open = new ProcessStartInfo("tg://settings");
			open.UseShellExecute = true;
			using (Process.Start(open)) { }
			settingsProbeAt = clock.ElapsedMilliseconds + 1600;
		}
		catch (Exception)
		{
			OpenMainMenu();
		}
	}

	private void CheckSettingsProbe()
	{
		if (settingsProbeAt == 0 || clock.ElapsedMilliseconds < settingsProbeAt) return;
		settingsProbeAt = 0;
		if (window == IntPtr.Zero) return;
		int after = Native.SampleWindow(window, FrameOf(window), settingsProbePoint);
		SectionLayout l = edges.Current;
		bool opened = (l != null && l.Modal) || (settingsProbeBefore != -1 && after != -1 && SectionLayout.Diff(settingsProbeBefore, after) >= 6);
		// Telegram didn't take the settings link: its main menu has Settings.
		if (!opened) OpenMainMenu();
	}

	internal void OpenMainMenu()
	{
		SectionLayout l = edges.Current;
		if (window == IntPtr.Zero || l == null || l.Menu.IsEmpty) return;
		// The menu panel slides in over the rail: show the real rail meanwhile.
		lift.Suspend(1200);
		edges.RescanSoon(clock.ElapsedMilliseconds);
		Rectangle f = FrameOf(window);
		menuClickPoint = new Point(f.Left + l.Menu.X + l.Menu.Width / 2, f.Top + l.Menu.Y + l.Menu.Height / 2);
		menuProbePoint = new Point(f.Left + Math.Max(l.Split + (f.Width - l.Split) / 2, f.Width * 3 / 4), f.Top + f.Height / 2);
		menuProbeBefore = Native.SampleWindow(window, f, menuProbePoint);
		Native.SetForegroundWindow(window);
		Native.PostClick(window, menuClickPoint);
		menuProbeAt = clock.ElapsedMilliseconds + 450;
	}

	private void CheckMenuProbe()
	{
		if (menuProbeAt == 0 || clock.ElapsedMilliseconds < menuProbeAt) return;
		menuProbeAt = 0;
		if (window == IntPtr.Zero) return;
		Rectangle f = FrameOf(window);
		int after = Native.SampleWindow(window, f, menuProbePoint);
		if (menuProbeBefore != -1 && after != -1 && SectionLayout.Diff(menuProbeBefore, after) < 6)
		{
			// Telegram ignored the posted click; send a real one to the hidden menu button.
			lights.Suspend(300);
			Native.InjectClick(menuClickPoint);
		}
	}

	// After the setup offered the theme, fill Telegram's own "Choose from file"
	// dialog (Settings > Chat Settings) with it, so applying it is one click.
	private void AssistTheme()
	{
		long now = clock.ElapsedMilliseconds;
		if (themeAssistUntil == 0 || now < themeAssistNext) return;
		themeAssistNext = now + 350;
		if (now > themeAssistUntil || slateSeen || !File.Exists(ThemeAssist.NotePath))
		{
			themeAssistUntil = 0;
			ThemeAssist.Finish();
			return;
		}
		if (pid != 0 && ThemeAssist.Poll(pid)) Report("Theme file handed to Telegram; click Apply, then Keep.");
	}

	protected override void ExitThreadCore()
	{
		timer.Stop();
		liftTimer.Stop();
		events.Dispose();
		SystemEvents.SessionEnding -= OnSessionEnding;
		Detach();
		Native.Unround(window);
		Native.RestoreCaption(window);
		handles.Dispose();
		midGrip.Dispose();
		topGrip.Dispose();
		grip.Dispose();
		guard.Dispose();
		gear.Dispose();
		lights.Dispose();
		band.Dispose();
		edges.Dispose();
		lift.Dispose();
		tabs.Dispose();
		gaps.Dispose();
		liftTimer.Dispose();
		pane.Dispose();
		frost.Dispose();
		timer.Dispose();
		Report("Off; native window opacity restored.");
		base.ExitThreadCore();
	}
}

internal sealed class WinEvents : IDisposable
{
	internal const uint Foreground = 0x0003;
	internal const uint MoveSizeStart = 0x000A;
	internal const uint MoveSizeEnd = 0x000B;
	internal const uint MinimizeStart = 0x0016;
	internal const uint MinimizeEnd = 0x0017;
	internal const uint Show = 0x8002;
	internal const uint Hide = 0x8003;
	internal const uint LocationChange = 0x800B;

	internal delegate void Handler(uint ev, IntPtr hwnd, int idObject, int idChild);
	private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

	[DllImport("user32")]
	private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);

	[DllImport("user32")]
	private static extern bool UnhookWinEvent(IntPtr hook);

	private const uint OutOfContext = 0;
	private const uint SkipOwnProcess = 2;

	private readonly Handler handler;
	private readonly WinEventProc proc;
	private IntPtr foreground;
	private IntPtr system;
	private IntPtr objects;
	private int watched;

	internal WinEvents(Handler h)
	{
		handler = h;
		proc = Callback;
	}

	private void Callback(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
	{
		try
		{
			handler(ev, hwnd, idObject, idChild);
		}
		catch (Exception)
		{
		}
	}

	internal void Start()
	{
		if (foreground == IntPtr.Zero)
		{
			foreground = SetWinEventHook(Foreground, Foreground, IntPtr.Zero, proc, 0, 0, OutOfContext | SkipOwnProcess);
		}
	}

	internal void Watch(int pid)
	{
		if (pid == watched && system != IntPtr.Zero) return;
		Unwatch();
		watched = pid;
		system = SetWinEventHook(MoveSizeStart, MinimizeEnd, IntPtr.Zero, proc, (uint)pid, 0, OutOfContext | SkipOwnProcess);
		objects = SetWinEventHook(Show, LocationChange, IntPtr.Zero, proc, (uint)pid, 0, OutOfContext | SkipOwnProcess);
	}

	private void Unwatch()
	{
		if (system != IntPtr.Zero) UnhookWinEvent(system);
		if (objects != IntPtr.Zero) UnhookWinEvent(objects);
		system = objects = IntPtr.Zero;
		watched = 0;
	}

	public void Dispose()
	{
		Unwatch();
		if (foreground != IntPtr.Zero) UnhookWinEvent(foreground);
		foreground = IntPtr.Zero;
	}
}

internal static class Program
{
	private static int Inspect(string path)
	{
		int id;
		IntPtr tg = GlassSession.FindTelegram(out id);
		bool managed = tg != IntPtr.Zero && Native.HasGlass(tg);
		uint key;
		byte alpha;
		uint flags;
		bool layered = Native.GetLayeredWindowAttributes(tg, out key, out alpha, out flags);
		IntPtr behind = Native.GetWindow(tg, 2u);
		uint behindPid;
		Native.GetWindowThreadProcessId(behind, out behindPid);
		bool ours = false;
		if (behindPid != 0)
		{
			try
			{
				using (Process p = Process.GetProcessById((int)behindPid)) ours = p.ProcessName == "TelegramFjordGlass";
			}
			catch (ArgumentException) { }
		}
		Rectangle frame = Native.Frame(tg);
		string info = "";
		if (tg != IntPtr.Zero) SectionLayout.Read(tg, frame, out info);
		Native.Rect r;
		bool aligned = ours && Native.GetWindowRect(behind, out r) && frame == r.ToRectangle();
		IntPtr above = Native.GetWindow(tg, 3u);
		uint abovePid;
		Native.GetWindowThreadProcessId(above, out abovePid);
		bool sections = ours && abovePid == behindPid && Native.IsWindowVisible(above);
		File.WriteAllLines(path, new string[]
		{
			"Telegram PID: " + id,
			"Managed glass: " + managed,
			"Live window alpha: " + (layered ? alpha.ToString() : "opaque/native"),
			"Immediate backdrop is Fjord Glass: " + ours,
			"Backdrop aligned to visible frame: " + aligned,
			"Pane geometry: " + info,
			"Rounded sections visible above Telegram: " + sections
		});
		return (!managed || !aligned) ? 1 : 0;
	}

	private static bool SelfTest(string path)
	{
		List<string> list = new List<string>();
		try
		{
			using (Bitmap bitmap = new Bitmap(640, 320))
			{
				using (Graphics g = Graphics.FromImage(bitmap))
				{
					g.Clear(Color.White);
					g.FillRectangle(Brushes.Black, 0, 0, 320, 320);
				}
				Rectangle all = new Rectangle(0, 0, 640, 320);
				using (Bitmap blur = DesktopFrost.MakeBlur(bitmap, all, all, 2, Color.Black))
				{
					int y = blur.Height / 2;
					int a = blur.GetPixel(2, y).R;
					int b = blur.GetPixel(blur.Width / 2, y).R;
					int c = blur.GetPixel(blur.Width - 3, y).R;
					if (a + 20 >= b || b + 20 >= c) throw new Exception("Blur did not soften the hard boundary.");
					list.Add("Wallpaper edge after blur: " + a + ", " + b + ", " + c);
				}
			}
			SectionLayout l = new SectionLayout();
			l.Top = 30; l.Rail = 72; l.Split = 352; l.SelectedTop = 126; l.SelectedBottom = 190;
			l.HeaderTop = 30; l.HeaderBottom = 85; l.Composer = true; l.Scale = 1f; l.ListColor = SectionLayout.List;
			using (Bitmap edgesBmp = SectionEdges.Draw(new Size(980, 640), l))
			{
				if (edgesBmp.GetPixel(72, 310).A < 60 || edgesBmp.GetPixel(352, 310).A < 60 || edgesBmp.GetPixel(210, 310).A != 0 || edgesBmp.GetPixel(730, 310).A != 0 || edgesBmp.GetPixel(368, 619).A != 0 || edgesBmp.GetPixel(205, 155).A != 0)
					throw new Exception("Panel mask obscured content or missed a native divider.");
				list.Add("Panel gutters, voice/content centers and real composer controls: passed");
			}
			using (Bitmap stripBmp = TitleBand.Render(new Size(980, 640), l, null))
			{
				// The title band also covers Telegram's first client row.
				if (stripBmp.Height != l.Top + 1 || stripBmp.GetPixel(200, l.Top).A != 255) throw new Exception("Title strip missing.");
				list.Add("Unified title strip: passed");
			}
			File.WriteAllLines(path, list);
			return true;
		}
		catch (Exception ex)
		{
			list.Add("Failed: " + ex);
			File.WriteAllLines(path, list);
			return false;
		}
	}

	internal static void Crash(string where, object error)
	{
		try
		{
			Directory.CreateDirectory(GlassSession.StateDir);
			File.AppendAllText(Path.Combine(GlassSession.StateDir, "crash.txt"), DateTime.Now.ToString("s") + " v" + GlassSession.Version + " " + where + ": " + error + Environment.NewLine);
		}
		catch (Exception) { }
	}

	[STAThread]
	private static int Main(string[] args)
	{
		AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash("unhandled", e.ExceptionObject);
		Application.ThreadException += (s, e) => Crash("ui thread", e.Exception);
		Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
		Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
		if (args.Length == 2 && args[0] == "--self-test") return SelfTest(args[1]) ? 0 : 1;
		if (args.Length == 2 && args[0] == "--inspect") return Inspect(args[1]);
		if (args.Length == 1 && args[0] == "--stop") return GlassInstall.StopHelper();
		if (args.Length == 1 && args[0] == "--enable") return GlassInstall.Switch(true);
		if (args.Length == 1 && args[0] == "--disable") return GlassInstall.Switch(false);
		if (args.Length == 1 && args[0] == "--update")
		{
			// Started by the running helper to apply a new build: no prompts.
			int updated = GlassInstall.Switch(true);
			if (updated == 0) GlassInstall.CheckStarted(true);
			return updated;
		}
		if (args.Length == 0 && !GlassInstall.RunningInstalledCopy())
		{
			// Double-clicked a new build: install it over the running helper and restart.
			int code = GlassInstall.Switch(true);
			if (code == 0) GlassInstall.OfferTheme();
			if (code == 0) GlassInstall.CheckStarted();
			if (code != 0)
			{
				string why = "";
				try { why = File.ReadAllText(Path.Combine(GlassSession.StateDir, "switch-error.txt")); } catch (Exception) { }
				MessageBox.Show("Telegram Fjord Glass could not be installed.\n\n" + why, "Telegram Fjord Glass", MessageBoxButtons.OK, MessageBoxIcon.Warning);
			}
			return code;
		}
		bool createdNew;
		using (Mutex mutex = new Mutex(true, GlassSession.MutexName, out createdNew))
		{
			if (!createdNew) return 0;
			try
			{
				GlassSession.Starting();
				using (EventWaitHandle signal = new EventWaitHandle(false, EventResetMode.ManualReset, GlassSession.StopName))
				using (GlassSession context = new GlassSession(signal))
				{
					Application.Run(context);
				}
			}
			catch (Exception ex)
			{
				Crash("session", ex);
			}
			finally
			{
				mutex.ReleaseMutex();
			}
		}
		return 0;
	}
}

internal static class Native
{
	internal struct Rect
	{
		public int Left;
		public int Top;
		public int Right;
		public int Bottom;

		public Rectangle ToRectangle()
		{
			return Rectangle.FromLTRB(Left, Top, Right, Bottom);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MouseInput
	{
		public int dx;
		public int dy;
		public uint mouseData;
		public uint dwFlags;
		public uint time;
		public IntPtr extra;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Input
	{
		public uint type;
		public MouseInput mi;
	}

	internal const int Layered = 0x80000;
	internal const int ExStyle = -20;
	private const string Marker = "FjordGlass.Style.v1";
	// How opaque Telegram itself is over the blurred wallpaper. Lower = more of
	// the wallpaper shows through. opacity.txt in the state folder can override it
	// (140-255, or a percentage such as "75%").
	internal const byte DefaultAlpha = 200;
	internal static byte GlassAlpha = DefaultAlpha;

	internal static bool LoadOpacity()
	{
		byte next = DefaultAlpha;
		try
		{
			string file = Path.Combine(GlassSession.StateDir, "opacity.txt");
			if (File.Exists(file))
			{
				string text = File.ReadAllText(file).Trim();
				bool percent = text.EndsWith("%");
				int v;
				if (int.TryParse(text.TrimEnd(new char[] { '%' }).Trim(), out v))
				{
					if (percent || v <= 100) v = v * 255 / 100;
					next = (byte)Math.Max(140, Math.Min(255, v));
				}
			}
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
		bool changed = next != GlassAlpha;
		GlassAlpha = next;
		return changed;
	}

	[DllImport("user32")] internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
	[DllImport("user32")] internal static extern bool IsIconic(IntPtr window);
	[DllImport("user32")] internal static extern bool IsWindowVisible(IntPtr window);
	[DllImport("user32")] internal static extern bool IsWindow(IntPtr window);
	[DllImport("user32")] internal static extern bool GetWindowRect(IntPtr window, out Rect rect);
	[DllImport("user32")] internal static extern IntPtr GetWindow(IntPtr window, uint cmd);
	[DllImport("user32", EntryPoint = "GetWindowLongW")] internal static extern int GetLong(IntPtr window, int index);
	[DllImport("user32", EntryPoint = "SetWindowLongW", SetLastError = true)] internal static extern int SetLong(IntPtr window, int index, int value);
	[DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder name, int length);
	[DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
	[DllImport("user32")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
	[DllImport("user32")] internal static extern bool IsZoomed(IntPtr window);
	[DllImport("user32", SetLastError = true)] internal static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
	[DllImport("user32", SetLastError = true)] internal static extern bool GetLayeredWindowAttributes(IntPtr window, out uint key, out byte alpha, out uint flags);
	[DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
	[DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);
	[DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr window, string name);
	[DllImport("user32")] private static extern bool RedrawWindow(IntPtr window, IntPtr rect, IntPtr region, uint flags);
	[DllImport("user32", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
	[DllImport("user32")] internal static extern bool ShowWindow(IntPtr window, int cmd);
	[DllImport("user32")] private static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
	[DllImport("gdi32")] private static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int ellipseW, int ellipseH);
	[DllImport("gdi32")] private static extern bool DeleteObject(IntPtr o);
	[DllImport("user32")] internal static extern uint GetDpiForWindow(IntPtr window);
	[DllImport("dwmapi", EntryPoint = "DwmGetWindowAttribute")] private static extern int GetFrame(IntPtr window, int attr, out Rect rect, int size);
	[DllImport("dwmapi", EntryPoint = "DwmGetWindowAttribute")] private static extern int GetDwmInt(IntPtr window, int attr, out int value, int size);
	[DllImport("user32")] internal static extern IntPtr GetForegroundWindow();
	[DllImport("user32")] internal static extern bool SetForegroundWindow(IntPtr window);
	[DllImport("user32")] internal static extern bool PostMessage(IntPtr window, uint msg, IntPtr w, IntPtr l);
	[DllImport("user32")] internal static extern IntPtr SendMessageTimeout(IntPtr window, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
	[DllImport("user32")] internal static extern bool ScreenToClient(IntPtr window, ref Point p);
	[DllImport("user32")] internal static extern bool ClientToScreen(IntPtr window, ref Point p);
	[DllImport("user32")] private static extern bool GetCursorPos(out Point p);
	[DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
	[DllImport("user32")] private static extern IntPtr GetWindowDC(IntPtr w);
	[DllImport("user32")] private static extern int ReleaseDC(IntPtr w, IntPtr dc);
	[DllImport("gdi32")] private static extern uint GetPixel(IntPtr dc, int x, int y);

	internal static Rectangle Frame(IntPtr w)
	{
		Rect rect;
		if (GetFrame(w, 9, out rect, 16) != 0 && !GetWindowRect(w, out rect)) return Rectangle.Empty;
		return rect.ToRectangle();
	}

	internal static bool Cloaked(IntPtr w)
	{
		int value;
		return GetDwmInt(w, 14, out value, 4) == 0 && value != 0;
	}

	internal static bool FitsMainWindow(IntPtr w, int processId)
	{
		if (w == IntPtr.Zero || !IsWindow(w)) return false;
		uint pid;
		GetWindowThreadProcessId(w, out pid);
		StringBuilder name = new StringBuilder(128);
		GetClassName(w, name, name.Capacity);
		if (pid != processId || !name.ToString().StartsWith("Qt", StringComparison.Ordinal) || GetWindow(w, 4u) != IntPtr.Zero) return false;
		if ((GetLong(w, -16) & 0x40000) != 0) return true;
		// Newer Telegram builds (7.x) draw their own frame without WS_THICKFRAME.
		if (IsIconic(w)) return true;
		Rect r;
		return IsWindowVisible(w) && GetWindowRect(w, out r) && r.ToRectangle().Width >= 400 && r.ToRectangle().Height >= 300;
	}

	internal static bool ForegroundIs(int processId)
	{
		IntPtr fg = GetForegroundWindow();
		if (fg == IntPtr.Zero) return false;
		uint pid;
		GetWindowThreadProcessId(fg, out pid);
		return pid == processId;
	}

	internal static int Radius(IntPtr window)
	{
		if (IsZoomed(window)) return 0;
		return Math.Max(10, (int)(GetDpiForWindow(window) * 16 / 96));
	}

	internal static void RoundPanel(IntPtr pane, Size size, int diameter)
	{
		IntPtr rgn = diameter == 0 ? IntPtr.Zero : RoundedRegion(0, 0, size.Width, size.Height, diameter / 2f);
		if (SetWindowRgn(pane, rgn, true) == 0 && rgn != IntPtr.Zero) DeleteObject(rgn);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Pt
	{
		public int X;
		public int Y;
	}

	[DllImport("gdi32", SetLastError = true)] private static extern IntPtr CreatePolygonRgn([In] Pt[] points, int count, int mode);

	internal static string LastRegion = "none";

	// A rounded rectangle traced from the same circle the overlay paints, pulled in
	// a hair, so nothing underneath peeks past the drawn corner (GDI's
	// CreateRoundRectRgn corners bulge out by a couple of pixels).
	// The arcs sit RegionPull px inside the painted corner (the overlays paint an
	// opaque anti-aliased band there), the straight edges stay on the frame.
	internal const float RegionPull = 1.75f;

	internal static IntPtr RoundedRegion(int x, int y, int w, int h, float radius)
	{
		float r = Math.Max(1f, radius - RegionPull);
		const int steps = 24;
		Pt[] pts = new Pt[4 * (steps + 3)];
		float[,] corners = { { x + radius, y + radius, 180f }, { x + w - radius, y + radius, 270f }, { x + w - radius, y + h - radius, 0f }, { x + radius, y + h - radius, 90f } };
		int n = 0;
		for (int c = 0; c < 4; c++)
		{
			// On the frame edge where this corner starts...
			double a0 = corners[c, 2] * Math.PI / 180.0;
			pts[n].X = (int)Math.Round(corners[c, 0] + Math.Cos(a0) * radius);
			pts[n].Y = (int)Math.Round(corners[c, 1] + Math.Sin(a0) * radius);
			n++;
			for (int i = 0; i <= steps; i++)
			{
				double a = (corners[c, 2] + 90.0 * i / steps) * Math.PI / 180.0;
				pts[n].X = (int)Math.Round(corners[c, 0] + Math.Cos(a) * r);
				pts[n].Y = (int)Math.Round(corners[c, 1] + Math.Sin(a) * r);
				n++;
			}
			// ...and back on the frame edge where it ends.
			double a1 = (corners[c, 2] + 90.0) * Math.PI / 180.0;
			pts[n].X = (int)Math.Round(corners[c, 0] + Math.Cos(a1) * radius);
			pts[n].Y = (int)Math.Round(corners[c, 1] + Math.Sin(a1) * radius);
			n++;
		}
		IntPtr rgn = CreatePolygonRgn(pts, pts.Length, 2);
		if (rgn != IntPtr.Zero) return rgn;
		// Fallback: GDI's round-rect, slightly more rounded so its corners stay inside the drawn edge.
		int d = (int)Math.Round(radius * 2f) + 4;
		return CreateRoundRectRgn(x, y, x + w + 1, y + h + 1, d, d);
	}

	internal static bool HasGlass(IntPtr w)
	{
		uint key;
		byte alpha;
		uint flags;
		return GetProp(w, Marker) != IntPtr.Zero && GetLayeredWindowAttributes(w, out key, out alpha, out flags) && flags == 2 && alpha == GlassAlpha;
	}

	internal static bool ApplyTo(IntPtr w, out string detail)
	{
		detail = "";
		if (HasGlass(w)) return true;
		if (GetProp(w, Marker) != IntPtr.Zero) Restore(w);
		int ex = GetLong(w, -20);
		bool wasLayered = (ex & Layered) != 0;
		uint key;
		byte alpha;
		uint flags;
		if (wasLayered && (!GetLayeredWindowAttributes(w, out key, out alpha, out flags) || flags != 2 || alpha != 255))
		{
			detail = "Telegram manages its own window opacity";
			return false;
		}
		if (!SetProp(w, Marker, new IntPtr(wasLayered ? 2 : 1)))
		{
			detail = "Window access: " + Marshal.GetLastWin32Error();
			return false;
		}
		if (!wasLayered) SetLong(w, -20, ex | Layered);
		if ((GetLong(w, -20) & Layered) == 0 || !SetLayeredWindowAttributes(w, 0u, GlassAlpha, 2u))
		{
			detail = "Window opacity: " + Marshal.GetLastWin32Error();
			if (!wasLayered) SetLong(w, -20, GetLong(w, -20) & ~Layered);
			RemoveProp(w, Marker);
			return false;
		}
		return true;
	}

	internal static void Restore(IntPtr w)
	{
		if (w == IntPtr.Zero || !IsWindow(w)) return;
		int mark = GetProp(w, Marker).ToInt32();
		if (mark != 1 && mark != 2) return;
		uint key;
		byte alpha;
		uint flags;
		// Any alpha we set (older builds used other values) goes back to opaque.
		if (GetLayeredWindowAttributes(w, out key, out alpha, out flags) && flags == 2)
		{
			SetLayeredWindowAttributes(w, 0u, 255, 2u);
			if (mark == 1) SetLong(w, -20, GetLong(w, -20) & ~Layered);
			RedrawWindow(w, IntPtr.Zero, IntPtr.Zero, 1153u);
		}
		RemoveProp(w, Marker);
	}

	// Put `wnd` directly above `below` in z-order (and show it) at `pos`.
	internal static void StackAbove(IntPtr wnd, IntPtr below, Point pos, bool moved)
	{
		IntPtr above = GetWindow(below, 3u);
		if (above == wnd && IsWindowVisible(wnd) && !moved) return;
		if (above == wnd) above = GetWindow(wnd, 3u);
		if (above != IntPtr.Zero && (GetLong(above, -20) & 8) != 0 && (GetLong(below, -20) & 8) == 0) above = IntPtr.Zero;
		SetWindowPos(wnd, above, pos.X, pos.Y, 0, 0, 0x0251u);
	}

	internal static IntPtr Point32(Point p)
	{
		return new IntPtr((p.Y << 16) | (p.X & 0xFFFF));
	}

	internal static void PostClick(IntPtr window, Point screen)
	{
		Point c = screen;
		ScreenToClient(window, ref c);
		IntPtr lp = Point32(c);
		PostMessage(window, 0x0200, IntPtr.Zero, lp);
		PostMessage(window, 0x0201, new IntPtr(1), lp);
		PostMessage(window, 0x0202, IntPtr.Zero, lp);
	}

	[DllImport("user32")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

	// Ctrl+<key> to the foreground window (Telegram, just brought forward).
	internal static void SendCtrl(byte key)
	{
		Thread.Sleep(40);
		keybd_event(0x11, 0, 0u, UIntPtr.Zero);
		keybd_event(key, 0, 0u, UIntPtr.Zero);
		keybd_event(key, 0, 2u, UIntPtr.Zero);
		keybd_event(0x11, 0, 2u, UIntPtr.Zero);
	}

	internal static void InjectClick(Point screen, bool right = false)
	{
		Point old;
		if (!GetCursorPos(out old)) return;
		Rectangle vs = SystemInformation.VirtualScreen;
		Func<Point, MouseInput> move = p => new MouseInput
		{
			dx = (int)((p.X - vs.Left) * 65535L / Math.Max(1, vs.Width - 1)),
			dy = (int)((p.Y - vs.Top) * 65535L / Math.Max(1, vs.Height - 1)),
			dwFlags = 0x0001 | 0x8000 | 0x4000
		};
		Input[] seq = new Input[4];
		seq[0].mi = move(screen);
		seq[1].mi = move(screen); seq[1].mi.dwFlags |= right ? 0x0008u : 0x0002u;
		seq[2].mi = move(screen); seq[2].mi.dwFlags |= right ? 0x0010u : 0x0004u;
		seq[3].mi = move(old);
		SendInput(4, seq, Marshal.SizeOf(typeof(Input)));
	}

	// Raw pixel Telegram itself painted at a screen point (-1 if unavailable).
	internal static int SampleWindow(IntPtr window, Rectangle frame, Point screen)
	{
		Rect wr;
		if (window == IntPtr.Zero || !GetWindowRect(window, out wr)) return -1;
		IntPtr dc = GetWindowDC(window);
		if (dc == IntPtr.Zero) return -1;
		try
		{
			uint c = GetPixel(dc, screen.X - wr.Left, screen.Y - wr.Top);
			if (c == 0xFFFFFFFF) return -1;
			return (int)(((c & 0xFF) << 16) | (c & 0xFF00) | ((c >> 16) & 0xFF));
		}
		finally
		{
			ReleaseDC(window, dc);
		}
	}

	internal static int HitTest(IntPtr window, Point screen)
	{
		IntPtr result;
		if (SendMessageTimeout(window, 0x0084, IntPtr.Zero, Point32(screen), 0x0002, 60, out result) == IntPtr.Zero) return -999;
		return result.ToInt32();
	}

	internal static void SysCommand(IntPtr window, int command)
	{
		PostMessage(window, 0x0112, new IntPtr(command), IntPtr.Zero);
	}

	[DllImport("user32")] private static extern bool ReleaseCapture();

	// Hand a press on one of our title-strip windows to Windows' own move loop.
	internal static void BeginDrag(IntPtr window)
	{
		Point p;
		GetCursorPos(out p);
		ReleaseCapture();
		if (GetForegroundWindow() != window) SetForegroundWindow(window);
		PostMessage(window, 0x0112, new IntPtr(0xF012), Point32(p));
	}

	// Round the visible frame with a real window region (Windows 11 only rounds
	// 8px, and not at all once the caption is gone). The invisible resize borders
	// fall outside the region, so ResizeHandles stands in for them.
	internal static void RoundWindow(IntPtr w, Rectangle frame, int radius)
	{
		Rect wr;
		if (w == IntPtr.Zero || !GetWindowRect(w, out wr)) return;
		int ox = frame.Left - wr.Left, oy = frame.Top - wr.Top;
		IntPtr rgn = RoundedRegion(ox, oy, frame.Width, frame.Height, radius);
		if (rgn == IntPtr.Zero)
		{
			LastRegion = "create failed " + Marshal.GetLastWin32Error();
			return;
		}
		if (SetWindowRgn(w, rgn, true) == 0)
		{
			LastRegion = "set failed " + Marshal.GetLastWin32Error();
			DeleteObject(rgn);
			return;
		}
		LastRegion = "ok " + frame.Size + " r" + radius;
	}

	[DllImport("user32")] private static extern int GetWindowRgnBox(IntPtr w, out Rect r);

	internal static bool HasRegion(IntPtr w)
	{
		Rect r;
		return w != IntPtr.Zero && GetWindowRgnBox(w, out r) != 0;
	}

	internal static void Unround(IntPtr w)
	{
		if (w != IntPtr.Zero && IsWindow(w)) SetWindowRgn(w, IntPtr.Zero, true);
	}

	// Start Windows' own sizing loop from one of our edge handles.
	internal static void BeginSize(IntPtr window, int edge)
	{
		Point p;
		GetCursorPos(out p);
		ReleaseCapture();
		if (GetForegroundWindow() != window) SetForegroundWindow(window);
		PostMessage(window, 0x0112, new IntPtr(0xF000 + edge), Point32(p));
	}

	internal static void ToggleZoom(IntPtr window)
	{
		SysCommand(window, IsZoomed(window) ? 0xF120 : 0xF030);
	}

	// Replay a click at the cursor (used after hiding our own handle window).
	internal static void ClickHere(bool right)
	{
		Input[] seq = new Input[2];
		seq[0].mi.dwFlags = right ? 0x0008u : 0x0002u;
		seq[1].mi.dwFlags = right ? 0x0010u : 0x0004u;
		SendInput(2, seq, Marshal.SizeOf(typeof(Input)));
	}

	private const int Caption = 0x00C00000;
	private const string CaptionMarker = "FjordGlass.Caption.v1";
	[DllImport("user32")] private static extern bool GetClientRect(IntPtr w, out Rect r);

	internal static bool CaptionStripped(IntPtr w)
	{
		if (w == IntPtr.Zero || GetProp(w, CaptionMarker) == IntPtr.Zero) return false;
		// Telegram (Qt) can put its title bar back by itself; notice it, so the
		// helper removes it again instead of leaving it up.
		if ((GetLong(w, -16) & Caption) == Caption)
		{
			RemoveProp(w, CaptionMarker);
			return false;
		}
		return true;
	}

	private static Rectangle ClientOnScreen(IntPtr w)
	{
		Rect c;
		GetClientRect(w, out c);
		Point o = Point.Empty;
		ClientToScreen(w, ref o);
		return new Rectangle(o.X, o.Y, c.Right - c.Left, c.Bottom - c.Top);
	}

	// Change the caption bit while keeping Telegram's client rectangle exactly
	// where it is, so its content neither moves nor re-lays out (and the
	// position Telegram saves does not drift between runs).
	private static void SetCaption(IntPtr w, bool on)
	{
		int style = GetLong(w, -16);
		int next = on ? (style | Caption) : (style & ~Caption);
		if (next == style) return;
		bool keepClient = !IsIconic(w) && !IsZoomed(w) && IsWindowVisible(w);
		Rectangle client = ClientOnScreen(w);
		SetLong(w, -16, next);
		SetWindowPos(w, IntPtr.Zero, 0, 0, 0, 0, 0x0237u); // NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED|NOOWNERZORDER
		if (!keepClient || client.Width <= 0 || client.Height <= 0) return;
		Rect wr;
		GetWindowRect(w, out wr);
		Rectangle now = ClientOnScreen(w);
		int left = now.Left - wr.Left, top = now.Top - wr.Top;
		int right = wr.Right - now.Right, bottom = wr.Bottom - now.Bottom;
		Rectangle target = Rectangle.FromLTRB(client.Left - left, client.Top - top, client.Right + right, client.Bottom + bottom);
		SetWindowPos(w, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, 0x0214u); // NOZORDER|NOACTIVATE|NOOWNERZORDER
		// Nudge so Qt re-reads its frame margins with the new style.
		SetWindowPos(w, IntPtr.Zero, target.X + 1, target.Y, 0, 0, 0x0215u);
		SetWindowPos(w, IntPtr.Zero, target.X, target.Y, 0, 0, 0x0215u);
	}

	internal static bool StripCaption(IntPtr w)
	{
		if (w == IntPtr.Zero || !IsWindow(w) || IsIconic(w)) return false;
		if ((GetLong(w, -16) & Caption) != Caption) return false;
		SetProp(w, CaptionMarker, new IntPtr(1));
		SetCaption(w, false);
		return true;
	}

	internal static void RestoreCaption(IntPtr w)
	{
		if (!CaptionStripped(w) || !IsWindow(w)) return;
		RemoveProp(w, CaptionMarker);
		SetCaption(w, true);
	}

	[DllImport("user32")] private static extern IntPtr GetDC(IntPtr w);
	[DllImport("gdi32")] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int sx, int sy, uint rop);

	// Telegram's own pixels (its window surface, without our overlays).
	internal static Bitmap CaptureWindow(IntPtr window)
	{
		Rect r;
		if (!GetWindowRect(window, out r)) return null;
		Rectangle rect = r.ToRectangle();
		if (rect.Width < 1 || rect.Height < 1 || (long)rect.Width * rect.Height > 16000000) return null;
		Bitmap bmp = new Bitmap(rect.Width, rect.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
		IntPtr dc = GetWindowDC(window);
		try
		{
			using (Graphics g = Graphics.FromImage(bmp))
			{
				IntPtr hdc = g.GetHdc();
				try { BitBlt(hdc, 0, 0, rect.Width, rect.Height, dc, 0, 0, 0x00CC0020u); }
				finally { g.ReleaseHdc(hdc); }
			}
		}
		finally
		{
			ReleaseDC(window, dc);
		}
		return bmp;
	}

	internal static Bitmap CaptureScreen(Rectangle area)
	{
		Bitmap bmp = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
		IntPtr screen = GetDC(IntPtr.Zero);
		try
		{
			using (Graphics g = Graphics.FromImage(bmp))
			{
				IntPtr hdc = g.GetHdc();
				try { BitBlt(hdc, 0, 0, area.Width, area.Height, screen, area.X, area.Y, 0x40CC0020u); }
				finally { g.ReleaseHdc(hdc); }
			}
		}
		finally
		{
			ReleaseDC(IntPtr.Zero, screen);
		}
		return bmp;
	}
}

internal sealed class GlassPane : Form
{
	private readonly DesktopFrost frost;
	private Rectangle last;
	private int lastRadius = -1;

	protected override CreateParams CreateParams
	{
		get
		{
			CreateParams cp = base.CreateParams;
			cp.ExStyle = (cp.ExStyle & ~0x40000) | 0x8000000 | 0x80 | 0x20 | 0x80000;
			cp.Style = int.MinValue;
			return cp;
		}
	}

	protected override bool ShowWithoutActivation { get { return true; } }

	internal GlassPane(DesktopFrost wallpaper)
	{
		frost = wallpaper;
		ShowInTaskbar = false;
		FormBorderStyle = FormBorderStyle.None;
		StartPosition = FormStartPosition.Manual;
		AutoScaleMode = AutoScaleMode.None;
		BackColor = DesktopFrost.Base;
		SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
	}

	protected override void OnHandleCreated(EventArgs e)
	{
		base.OnHandleCreated(e);
		Native.SetLayeredWindowAttributes(Handle, 0u, 255, 2u);
	}

	protected override void WndProc(ref Message m)
	{
		if (m.Msg == 0x84) m.Result = new IntPtr(-1);
		else if (m.Msg == 0x21) m.Result = new IntPtr(3);
		else base.WndProc(ref m);
	}

	protected override void OnPaint(PaintEventArgs e)
	{
		Graphics g = e.Graphics;
		g.Clear(DesktopFrost.Base);
		g.CompositingMode = CompositingMode.SourceCopy;
		g.InterpolationMode = InterpolationMode.NearestNeighbor;
		g.PixelOffsetMode = PixelOffsetMode.Half;
		foreach (DisplayFrost d in frost.Displays)
		{
			Rectangle hit = Rectangle.Intersect(d.Bounds, last);
			if (hit.IsEmpty) continue;
			Rectangle src = hit;
			src.Offset(-d.Bounds.Left, -d.Bounds.Top);
			Rectangle dst = hit;
			dst.Offset(-last.Left, -last.Top);
			g.DrawImage(d.Full, dst, src, GraphicsUnit.Pixel);
		}
	}

	internal bool Place(IntPtr target, Rectangle rect, int radius)
	{
		if (rect.Size != last.Size || radius != lastRadius)
		{
			Native.RoundPanel(Handle, rect.Size, radius * 2);
			lastRadius = radius;
		}
		bool moved = last != rect;
		bool hidden = !Native.IsWindowVisible(Handle);
		last = rect;
		if ((moved || hidden || Native.GetWindow(target, 2u) != Handle) && !Native.SetWindowPos(Handle, target, rect.X, rect.Y, rect.Width, rect.Height, 592u))
			return false;
		if (moved || hidden)
		{
			Invalidate();
			Update();
		}
		return true;
	}

	internal void Park()
	{
		if (IsHandleCreated && Native.IsWindowVisible(Handle)) Native.ShowWindow(Handle, 0);
	}
}

[ComImport]
[Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDesktopWallpaper
{
	void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.LPWStr)] string path);
	[return: MarshalAs(UnmanagedType.LPWStr)]
	string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string id);
	[return: MarshalAs(UnmanagedType.LPWStr)]
	string GetMonitorDevicePathAt(uint i);
	uint GetMonitorDevicePathCount();
	Native.Rect GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string id);
	void SetBackgroundColor(uint color);
	uint GetBackgroundColor();
	void SetPosition(int position);
	int GetPosition();
}

internal sealed class DisplayFrost : IDisposable
{
	internal readonly Rectangle Bounds;
	internal readonly Bitmap Blur;
	internal readonly string Key;
	private Bitmap full;

	internal DisplayFrost(Rectangle bounds, Bitmap blur, string key)
	{
		Bounds = bounds;
		Blur = blur;
		Key = key;
	}

	// The blurred wallpaper at full display resolution, rendered once so the
	// backdrop can follow a moving window with plain copies instead of rescaling.
	internal Bitmap Full
	{
		get
		{
			if (full == null)
			{
				Bitmap b = new Bitmap(Math.Max(1, Bounds.Width), Math.Max(1, Bounds.Height), PixelFormat.Format32bppPArgb);
				using (Graphics g = Graphics.FromImage(b))
				using (ImageAttributes ia = new ImageAttributes())
				{
					ia.SetWrapMode(WrapMode.TileFlipXY);
					g.InterpolationMode = InterpolationMode.HighQualityBilinear;
					g.PixelOffsetMode = PixelOffsetMode.HighQuality;
					g.DrawImage(Blur, new Rectangle(0, 0, b.Width, b.Height), 0, 0, Blur.Width, Blur.Height, GraphicsUnit.Pixel, ia);
				}
				full = b;
			}
			return full;
		}
	}

	public void Dispose()
	{
		Blur.Dispose();
		if (full != null) full.Dispose();
		full = null;
	}
}

internal sealed class DesktopFrost : IDisposable
{
	internal List<DisplayFrost> Displays = new List<DisplayFrost>();
	internal static readonly Color Base = Color.FromArgb(37, 60, 77);

	private static RectangleF Fit(Rectangle bounds, int w, int h, int pos)
	{
		if (pos == 2) return bounds;
		float sx = (float)bounds.Width / w;
		float sy = (float)bounds.Height / h;
		float s;
		switch (pos)
		{
			case 3: s = Math.Min(sx, sy); break;
			case 0: s = 1f; break;
			default: s = Math.Max(sx, sy); break;
		}
		float fw = w * s;
		float fh = h * s;
		return new RectangleF(bounds.Left + (bounds.Width - fw) / 2f, bounds.Top + (bounds.Height - fh) / 2f, fw, fh);
	}

	internal static Bitmap MakeBlur(Image src, Rectangle bounds, Rectangle desktop, int pos, Color letterbox)
	{
		int w = Math.Max(2, Math.Min(420, (bounds.Width + 13) / 14));
		int h = Math.Max(2, Math.Min(280, (bounds.Height + 13) / 14));
		using (Bitmap small = new Bitmap(w, h, PixelFormat.Format24bppRgb))
		{
			using (Graphics g = Graphics.FromImage(small))
			{
				g.Clear(letterbox);
				g.InterpolationMode = InterpolationMode.HighQualityBicubic;
				g.ScaleTransform((float)w / bounds.Width, (float)h / bounds.Height);
				g.TranslateTransform(-bounds.X, -bounds.Y);
				if (pos == 1)
				{
					using (TextureBrush brush = new TextureBrush(src, WrapMode.Tile)) g.FillRectangle(brush, bounds);
				}
				else
				{
					Rectangle area = pos == 5 ? desktop : bounds;
					RectangleF fit = Fit(area, src.Width, src.Height, pos);
					using (ImageAttributes ia = new ImageAttributes())
					{
						ia.SetWrapMode(WrapMode.TileFlipXY);
						g.DrawImage(src, Rectangle.Round(fit), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
					}
				}
			}
			int[] kernel = { 1, 6, 15, 20, 15, 6, 1 };
			int[] a = new int[w * h * 3];
			int[] b = new int[w * h * 3];
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					Color c = small.GetPixel(x, y);
					int i = 3 * (y * w + x);
					a[i] = c.R; a[i + 1] = c.G; a[i + 2] = c.B;
				}
			}
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
					for (int ch = 0; ch < 3; ch++)
					{
						int sum = 0;
						for (int k = -3; k <= 3; k++) sum += kernel[k + 3] * a[(y * w + Math.Min(w - 1, Math.Max(0, x + k))) * 3 + ch];
						b[(y * w + x) * 3 + ch] = (sum + 32) / 64;
					}
			Bitmap result = new Bitmap(w, h, PixelFormat.Format24bppRgb);
			int[] tint = { 51, 83, 106 };
			for (int y = 0; y < h; y++)
			{
				for (int x = 0; x < w; x++)
				{
					int i = (y * w + x) * 3;
					for (int ch = 0; ch < 3; ch++)
					{
						int sum = 0;
						for (int k = -3; k <= 3; k++) sum += kernel[k + 3] * b[(Math.Min(h - 1, Math.Max(0, y + k)) * w + x) * 3 + ch];
						a[i + ch] = ((sum + 32) / 64 * 4 + tint[ch] + 2) / 5;
					}
					result.SetPixel(x, y, Color.FromArgb(a[i], a[i + 1], a[i + 2]));
				}
			}
			return result;
		}
	}

	private static void Add(List<DisplayFrost> next, List<DisplayFrost> previous, Rectangle r, Rectangle desktop, string path, int pos, Color fill)
	{
		if (r.Width <= 0 || r.Height <= 0 || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
		string key = string.Concat(path, "|", File.GetLastWriteTimeUtc(path).Ticks, "|", r, "|", desktop, "|", pos, "|", fill.ToArgb());
		DisplayFrost known = previous.Find(d => d.Key == key);
		if (known != null)
		{
			next.Add(known);
			return;
		}
		try
		{
			using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			using (Image src = Image.FromStream(stream))
			{
				next.Add(new DisplayFrost(r, MakeBlur(src, r, desktop, pos, fill), key));
			}
		}
		catch (ArgumentException) { }
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
		catch (OutOfMemoryException) { }
	}

	internal bool Refresh()
	{
		List<DisplayFrost> list = new List<DisplayFrost>();
		Rectangle virtualScreen = SystemInformation.VirtualScreen;
		IDesktopWallpaper wp = null;
		try
		{
			Type type = Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD"));
			wp = (IDesktopWallpaper)Activator.CreateInstance(type);
			int position = wp.GetPosition();
			uint bg = wp.GetBackgroundColor();
			Color fill = Color.FromArgb((int)(bg & 0xFF), (int)((bg >> 8) & 0xFF), (int)((bg >> 16) & 0xFF));
			uint count = wp.GetMonitorDevicePathCount();
			for (uint i = 0; i < count; i++)
			{
				string id = wp.GetMonitorDevicePathAt(i);
				Add(list, Displays, wp.GetMonitorRECT(id).ToRectangle(), virtualScreen, wp.GetWallpaper(id), position, fill);
			}
		}
		catch (COMException) { }
		finally
		{
			if (wp != null) Marshal.ReleaseComObject(wp);
		}
		if (list.Count == 0)
		{
			string path = Registry.GetValue("HKEY_CURRENT_USER\\Control Panel\\Desktop", "Wallpaper", "") as string;
			foreach (Screen screen in Screen.AllScreens) Add(list, Displays, screen.Bounds, virtualScreen, path, 4, Base);
		}
		bool changed = list.Count != Displays.Count || list.Exists(d => !Displays.Contains(d));
		foreach (DisplayFrost d in Displays)
		{
			if (!list.Contains(d)) d.Dispose();
		}
		Displays = list;
		return changed;
	}

	public void Dispose()
	{
		foreach (DisplayFrost d in Displays) d.Dispose();
		Displays.Clear();
	}
}

// Reads the blurred backdrop the GlassPane shows, so opaque overlay pixels can
// reproduce exactly what a Telegram pixel at 218/255 over the glass looks like.
internal sealed class GlassSampler
{
	private sealed class Patch
	{
		internal Rectangle Area;
		internal int[] Pixels;
	}

	private readonly List<Patch> patches = new List<Patch>();
	private readonly int baseRgb = DesktopFrost.Base.ToArgb() & 0xFFFFFF;

	internal GlassSampler(DesktopFrost frost, Rectangle screenArea)
	{
		if (frost == null) return;
		foreach (DisplayFrost d in frost.Displays)
		{
			Rectangle hit = Rectangle.Intersect(d.Bounds, screenArea);
			if (hit.IsEmpty) continue;
			Rectangle local = hit;
			local.Offset(-d.Bounds.Left, -d.Bounds.Top);
			Bitmap full = d.Full;
			BitmapData data = full.LockBits(local, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
			try
			{
				int[] px = new int[hit.Width * hit.Height];
				for (int y = 0; y < hit.Height; y++)
					Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), px, y * hit.Width, hit.Width);
				patches.Add(new Patch { Area = hit, Pixels = px });
			}
			finally
			{
				full.UnlockBits(data);
			}
		}
	}

	internal int At(int sx, int sy)
	{
		foreach (Patch p in patches)
		{
			if (p.Area.Contains(sx, sy)) return p.Pixels[(sy - p.Area.Top) * p.Area.Width + (sx - p.Area.Left)] & 0xFFFFFF;
		}
		return baseRgb;
	}

	internal static int Over(int telegram, int glass)
	{
		int a = Native.GlassAlpha;
		int r = (((telegram >> 16) & 0xFF) * a + ((glass >> 16) & 0xFF) * (255 - a) + 127) / 255;
		int g = (((telegram >> 8) & 0xFF) * a + ((glass >> 8) & 0xFF) * (255 - a) + 127) / 255;
		int b = ((telegram & 0xFF) * a + (glass & 0xFF) * (255 - a) + 127) / 255;
		return (r << 16) | (g << 8) | b;
	}
}

internal static class GlassInstall
{
	private const string StartupKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
	private const string ValueName = "TelegramFjordGlass";

	internal static string InstalledPath
	{
		get { return Path.Combine(GlassSession.StateDir, "TelegramFjordGlass.exe"); }
	}

	[DllImport("shlwapi", CharSet = CharSet.Unicode)] private static extern int AssocQueryString(uint flags, int str, string assoc, string extra, StringBuilder output, ref uint size);

	private static string Association(string ext, int what)
	{
		uint size = 1024;
		StringBuilder sb = new StringBuilder((int)size);
		return AssocQueryString(0x400, what, ext, "open", sb, ref size) == 0 ? sb.ToString() : "";
	}

	// After installing: if Telegram isn't using the bundled theme yet, open it so
	// Telegram shows its "apply theme" preview (the user still clicks Apply), and
	// let the helper fill Telegram's own "Choose from file" dialog for a while.
	internal static void OfferTheme()
	{
		List<string> notes = new List<string>();
		try
		{
			string theme = ThemeAssist.ThemePath;
			if (!File.Exists(theme)) return;
			Thread.Sleep(1500);
			int pid;
			IntPtr tg = GlassSession.FindTelegram(out pid);
			string info = "";
			SectionLayout l = tg == IntPtr.Zero ? null : SectionLayout.Read(tg, Native.Frame(tg), out info);
			notes.Add("time " + DateTime.Now.ToString("s"));
			notes.Add("telegram " + (tg != IntPtr.Zero) + ", layout " + (l != null) + ", list colour " + (l == null ? "?" : l.ListColor.ToArgb().ToString("X8")) + ", slate " + (l != null && l.IsSlate));
			Probe(notes);
			// Whatever theme Telegram uses now is the user's choice: the glass adapts
			// to it, so the setup no longer pushes the bundled one.
			ThemeAssist.Finish();
			notes.Add("theme left as is");
		}
		catch (Exception ex)
		{
			notes.Add("error " + ex.Message);
		}
		finally
		{
			try { File.WriteAllLines(Path.Combine(GlassSession.StateDir, "theme-status.txt"), notes); } catch (Exception) { }
		}
	}

	internal static bool RunningInstalledCopy()
	{
		try
		{
			using (Process p = Process.GetCurrentProcess())
				return string.Equals(Path.GetFullPath(p.MainModule.FileName), Path.GetFullPath(InstalledPath), StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception)
		{
			return true;
		}
	}

	internal static int StopHelper()
	{
		try
		{
			using (EventWaitHandle handle = EventWaitHandle.OpenExisting(GlassSession.StopName)) handle.Set();
			using (Mutex mutex = Mutex.OpenExisting(GlassSession.MutexName))
			{
				bool owned = false;
				try { owned = mutex.WaitOne(6000); }
				catch (AbandonedMutexException) { owned = true; }
				if (owned) mutex.ReleaseMutex();
				else if (!KillOthers()) return 2;
			}
		}
		catch (WaitHandleCannotBeOpenedException) { }
		KillOthers();
		int unused;
		IntPtr tg = GlassSession.FindTelegram(out unused);
		Native.Restore(tg);
		Native.Unround(tg);
		Native.RestoreCaption(tg);
		return 0;
	}

	// A helper that doesn't answer the stop signal (stuck, or an old copy).
	private static bool KillOthers()
	{
		bool ok = true;
		int self;
		using (Process me = Process.GetCurrentProcess()) self = me.Id;
		foreach (Process p in Process.GetProcessesByName("TelegramFjordGlass"))
		{
			try
			{
				if (p.Id == self) continue;
				p.Kill();
				if (!p.WaitForExit(3000)) ok = false;
			}
			catch (Exception) { ok = false; }
			finally { p.Dispose(); }
		}
		return ok;
	}

	// What the setup sees of Telegram, for diagnosis.
	internal static void Probe(List<string> notes)
	{
		foreach (Process p in Process.GetProcessesByName("Telegram"))
		{
			try
			{
				IntPtr main = p.MainWindowHandle;
				StringBuilder cls = new StringBuilder(128);
				Native.GetClassName(main, cls, cls.Capacity);
				string product = "?";
				try { product = p.MainModule.FileVersionInfo.ProductName + " " + p.MainModule.FileVersionInfo.ProductVersion; } catch (Exception ex) { product = "module: " + ex.Message; }
				notes.Add("telegram pid " + p.Id + " main " + main.ToString("X") + " class " + cls + " style " + Native.GetLong(main, -16).ToString("X8") + " owner " + Native.GetWindow(main, 4u).ToString("X") + " fits " + Native.FitsMainWindow(main, p.Id) + " product " + product);
			}
			catch (Exception ex) { notes.Add("telegram probe: " + ex.Message); }
			finally { p.Dispose(); }
		}
		foreach (Process p in Process.GetProcessesByName("TelegramFjordGlass"))
		{
			try { notes.Add("helper pid " + p.Id + " started " + p.StartTime.ToString("s") + " responding " + p.Responding); }
			catch (Exception) { }
			finally { p.Dispose(); }
		}
	}

	private static byte[] Hash(string path)
	{
		using (FileStream s = File.OpenRead(path))
		using (SHA256 sha = SHA256.Create())
			return sha.ComputeHash(s);
	}

	private static void InstallBinary(string source, string target)
	{
		if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
		bool exists = File.Exists(target);
		if (exists && Hash(target).SequenceEqual(Hash(source))) return;
		string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			File.Copy(source, temp);
			if (exists)
			{
				if (StopHelper() != 0) throw new IOException("The previous glass helper is still finishing.");
				for (int attempt = 0; ; attempt++)
				{
					try
					{
						File.Replace(temp, target, null);
						break;
					}
					catch (IOException)
					{
						if (attempt == 30) throw;
						Thread.Sleep(100);
					}
				}
			}
			else
			{
				File.Move(temp, target);
			}
		}
		finally
		{
			if (File.Exists(temp)) File.Delete(temp);
		}
	}

	// A new build can be applied without the Run box: put the new setup next to
	// the helper plus an "apply-update.txt" note; the helper starts that setup,
	// which replaces and restarts the helper. (Only files in the user's own
	// folder are involved; anything able to write there could already replace
	// the helper itself.)
	internal static bool MaybeSelfUpdate()
	{
		string note = Path.Combine(GlassSession.StateDir, "apply-update.txt");
		if (!File.Exists(note)) return false;
		try { File.Delete(note); }
		catch (Exception) { return false; }
		string setup = Path.Combine(GlassSession.StateDir, "TelegramFjordGlass-Mac-Setup.exe");
		try
		{
			if (!File.Exists(setup)) return false;
			string self;
			using (Process p = Process.GetCurrentProcess()) self = p.MainModule.FileName;
			if (Hash(setup).SequenceEqual(Hash(self))) return false;
			ProcessStartInfo start = new ProcessStartInfo(setup, "--update");
			start.UseShellExecute = false;
			start.WorkingDirectory = GlassSession.StateDir;
			start.CreateNoWindow = true;
			using (Process.Start(start)) { }
			return true;
		}
		catch (Exception ex)
		{
			Program.Crash("self update", ex);
			return false;
		}
	}

	// After the setup: the helper should report within a few seconds.
	internal static void CheckStarted()
	{
		CheckStarted(false);
	}

	internal static void CheckStarted(bool quiet)
	{
		string status = Path.Combine(GlassSession.StateDir, "status.txt");
		string crash = Path.Combine(GlassSession.StateDir, "crash.txt");
		for (int i = 0; i < 40; i++)
		{
			Thread.Sleep(250);
			try
			{
				if (File.Exists(crash)) break;
				string text = File.ReadAllText(status);
				if (text.IndexOf("Active", StringComparison.Ordinal) >= 0 || text.IndexOf("Ready", StringComparison.Ordinal) >= 0) return;
			}
			catch (Exception) { }
		}
		List<string> notes = new List<string>();
		try { notes.Add("status: " + File.ReadAllText(status).Trim()); } catch (Exception) { }
		try { if (File.Exists(crash)) notes.Add(File.ReadAllText(crash).Trim()); } catch (Exception) { }
		Probe(notes);
		try { File.WriteAllLines(Path.Combine(GlassSession.StateDir, "start-check.txt"), notes); } catch (Exception) { }
		if (quiet) return;
		string shown = string.Join(Environment.NewLine, notes);
		if (shown.Length > 1500) shown = shown.Substring(0, 1500);
		MessageBox.Show("Telegram Fjord Glass did not start properly. Review the diagnostic details before sharing them in a bug report.\n\n" + shown, "Telegram Fjord Glass", MessageBoxButtons.OK, MessageBoxIcon.Warning);
	}

	internal static int Switch(bool enable)
	{
		string dir = GlassSession.StateDir;
		string target = InstalledPath;
		string quoted = "\"" + target + "\"";
		try
		{
			Directory.CreateDirectory(dir);
			using (Mutex setup = new Mutex(false, "Local\\TelegramFjordGlass.Setup.1"))
			{
				bool owned;
				try { owned = setup.WaitOne(9000); }
				catch (AbandonedMutexException) { owned = true; }
				if (!owned) return 2;
				try
				{
					using (RegistryKey run = Registry.CurrentUser.CreateSubKey(StartupKey))
					{
						if (enable)
						{
							string self;
							using (Process p = Process.GetCurrentProcess()) self = p.MainModule.FileName;
							if (!string.Equals(self, target, StringComparison.OrdinalIgnoreCase) && StopHelper() != 0) throw new IOException("The previous glass helper is still finishing.");
							try { File.Delete(Path.Combine(dir, "crash.txt")); } catch (Exception) { }
							InstallBinary(self, target);
							ProcessStartInfo start = new ProcessStartInfo(target);
							start.UseShellExecute = false;
							start.WorkingDirectory = dir;
							start.CreateNoWindow = true;
							using (Process.Start(start)) { }
							run.SetValue(ValueName, quoted, RegistryValueKind.String);
						}
						else
						{
							if (StopHelper() != 0) throw new IOException("The glass helper is still finishing.");
							if (string.Equals(run.GetValue(ValueName) as string, quoted, StringComparison.OrdinalIgnoreCase)) run.DeleteValue(ValueName, false);
						}
					}
				}
				finally
				{
					setup.ReleaseMutex();
				}
			}
			return 0;
		}
		catch (Exception ex)
		{
			try { File.WriteAllText(Path.Combine(dir, "switch-error.txt"), ex.Message); } catch (IOException) { }
			return 1;
		}
	}
}

internal sealed class SectionLayout
{
	internal int Top;
	internal int Rail;
	internal int Split;
	internal int SelectedTop;
	internal int SelectedBottom;
	internal int HeaderTop;
	internal int HeaderBottom;
	internal bool Composer;
	internal Rectangle Search;
	internal bool SearchFocused;
	internal float Scale;
	internal Color ListColor;
	// mac layout additions
	internal Color RailFill = RailColor;
	internal Color HeaderFill = Header;
	internal Rectangle Menu;      // the hamburger glyph, frame coordinates
	internal Rectangle Patch;     // area painted over the hamburger slot
	internal bool BottomFree;     // empty space at the rail bottom for Settings
	internal Color IconColor = Color.FromArgb(150, 154, 172);
	internal bool StripOnly;      // panels unknown right now; draw only the title strip
	internal bool Frameless;      // we removed the Windows caption; content starts at the top
	internal float Dim = 1f;      // Telegram darkens everything while a layer (info, settings) is open
	internal bool Modal;          // such a layer is open: skip decorations that could cover it
	internal int[] TopRow;        // live Telegram pixels under the top edge (strip-only fallback)
	internal SectionLayout Origin;// last confirmed layout this one was derived from
	internal float Corner = 8f;   // window corner radius in px (0 when maximized)
	internal int HeaderText;      // right edge of the chat title text (frame x), 0 if unknown
	internal int ComposerTop;     // top of Telegram's compose area (grows with multi-line text), 0 if unknown
	internal int RailNext;        // first painted row below the hamburger (frame y), 0 if none seen
	internal bool Generic;        // found by shape (unknown theme) rather than by known colours
	internal bool HeaderValid;    // a chat is open: Telegram shows a real header (title + bottom edge)
	internal int[] Backdrop;      // chat background right above the compose bar, per column from Split
	internal long BackdropKey;
	internal Color Accent = Color.FromArgb(90, 160, 230); // Telegram's accent (active folder, badges)
	internal int TabTop;          // top of our tab bar under the chat list (frame y), 0 if none
	internal int ToolsLeft;       // left edge of Telegram's header icons (search, ...), frame x, 0 if unknown
	internal bool Lifted;         // RailLift shows the folders moved up under the traffic lights
	internal int LiftTop;         // first row of the lifted folders (frame y)

	internal static readonly Color RailColor = Color.FromArgb(44, 46, 58);
	internal static readonly Color List = Color.FromArgb(39, 41, 52);
	internal static readonly Color Header = Color.FromArgb(46, 49, 61);
	internal static readonly Color Selected = Color.FromArgb(68, 71, 90);
	// "Fjord Slate" Telegram theme (steel blue-gray, like macOS over a blue wallpaper)
	internal static readonly Color RailSlate = Color.FromArgb(40, 64, 82);
	internal static readonly Color ListSlate = Color.FromArgb(51, 72, 87);
	internal static readonly Color HeaderSlate = Color.FromArgb(58, 80, 97);
	internal static readonly Color SelectedSlate = Color.FromArgb(66, 117, 154);

	private static bool IsRail(int c) { return Family(c, RailColor) || Family(c, RailSlate); }
	private static bool IsList(int c) { return Family(c, List) || Family(c, ListSlate); }
	private static bool IsHeader(int c) { return Family(c, Header) || Family(c, HeaderSlate); }
	private static bool Exactly(int c, Color a, Color b) { return Diff(c, a.ToArgb()) <= 2 || Diff(c, b.ToArgb()) <= 2; }

	internal string Signature
	{
		get
		{
			return string.Join("/", new object[] { Top, Rail, Split, SelectedTop, SelectedBottom, HeaderTop, HeaderBottom, Composer, Scale, ListColor.ToArgb(), Search, SearchFocused, RailFill.ToArgb(), HeaderFill.ToArgb(), Menu, Patch, BottomFree, IconColor.ToArgb(), StripOnly, Frameless, Dim.ToString("0.00"), Modal, Corner, HeaderText, TopRowKey, ComposerTop, Lifted, LiftTop, HeaderValid, BackdropKey, Accent.ToArgb(), TabTop, ToolsLeft });
		}
	}

	internal bool HasStrip
	{
		get { return Top >= (int)(14f * Scale); }
	}

	private long TopRowKey
	{
		get
		{
			if (TopRow == null) return 0;
			long sum = TopRow.Length;
			for (int i = 0; i < TopRow.Length; i += 7) sum = sum * 31 + (TopRow[i] & 0xFFFFFF);
			return sum;
		}
	}

	// Panels reach the window's top edge when a strip or a bare top border sits above them.
	internal float PanelTop
	{
		get { return (HasStrip || Frameless) ? 0f : Top + 1; }
	}

	internal float Tools(float chatWidth)
	{
		// Wide enough for every icon Telegram shows in this header (channels you
		// run have one more), measured from its pixels.
		if (ToolsLeft > Split)
		{
			float measured = Split + chatWidth - ToolsLeft + 11f * Scale;
			return Math.Max(60f * Scale, Math.Min(Math.Min(270f * Scale, chatWidth * 0.45f), measured));
		}
		return Math.Min(133f * Scale, (chatWidth - 16f * Scale) * 0.28f);
	}

	// Empty spots between our panels that should move the window when dragged
	// (like the empty parts of a mac title bar), frame coordinates.
	internal List<Rectangle> Gaps(Size frameSize)
	{
		List<Rectangle> list = new List<Rectangle>();
		if (StripOnly || !Frameless) return list;
		float s = Scale;
		int gut = (int)Math.Round(5f * s);
		int edge = (int)Math.Ceiling(8f * s);
		int top = Top + (int)(3f * s);
		int w = frameSize.Width, h = frameSize.Height;
		if (Rail > 0) list.Add(Rectangle.FromLTRB(Rail - gut, top, Rail + gut, h - edge));
		if (Split > Rail && w - Split > 100f * s)
		{
			int unit = (int)Math.Round(54f * s);
			if (HeaderValid && !Modal)
			{
				float chatWidth = w - Split;
				int tools = (int)Tools(chatWidth);
				int capTop = Math.Max(Top, HeaderTop) + (int)(3f * s);
				int capBottom = HeaderBottom - (int)(6f * s);
				int titleRight = w - tools - gut;
				int actionsLeft = w - tools + gut;
				list.Add(Rectangle.FromLTRB(Split - gut, top, Split + gut, HeaderBottom));
				list.Add(Rectangle.FromLTRB(Split + gut, capBottom, w - edge, HeaderBottom));
				if (actionsLeft - titleRight >= 3) list.Add(Rectangle.FromLTRB(titleRight, capTop, actionsLeft, capBottom));
			}
			else if (!HeaderValid)
			{
				// No chat open: the empty top of the chat column.
				list.Add(Rectangle.FromLTRB(Split - gut, top, w - edge, Top + unit));
			}
		}
		list.RemoveAll(r => r.Width < 3 || r.Height < 3);
		return list;
	}

	private Rectangle HeaderArea(int frameWidth)
	{
		if (StripOnly || !Frameless || Split <= 0 || !HeaderValid) return Rectangle.Empty;
		float s = Scale;
		int chatWidth = frameWidth - Split;
		int headTop = Math.Max(Top + 1, HeaderTop);
		if (chatWidth <= 260f * s || HeaderBottom - headTop <= 22f * s || HeaderBottom - headTop >= 82f * s) return Rectangle.Empty;
		int gut = (int)Math.Ceiling(5f * s);
		return Rectangle.FromLTRB(Split + gut, Top, frameWidth - (int)Tools(chatWidth) - gut, HeaderBottom - gut);
	}

	// Title part of the chat header: a click opens the profile, a drag moves the window.
	internal Rectangle HeaderClick(int frameWidth)
	{
		Rectangle all = HeaderArea(frameWidth);
		if (all.IsEmpty || HeaderText <= 0) return all;
		int right = Math.Min(all.Right, Math.Max(all.Left + (int)(120f * Scale), HeaderText + (int)(24f * Scale)));
		return Rectangle.FromLTRB(all.Left, all.Top, right, all.Bottom);
	}

	// Empty rest of the chat header: a pure drag handle (double-click zooms), like a mac title bar.
	internal Rectangle HeaderDrag(int frameWidth)
	{
		Rectangle all = HeaderArea(frameWidth);
		Rectangle click = HeaderClick(frameWidth);
		if (all.IsEmpty || click.Right >= all.Right - (int)(40f * Scale)) return Rectangle.Empty;
		return Rectangle.FromLTRB(click.Right, all.Top, all.Right, all.Bottom);
	}

	// The bundled "Fjord Slate" Telegram theme is active.
	internal bool IsSlate
	{
		get { return Diff(ListColor.ToArgb(), ListSlate.ToArgb()) <= 6; }
	}

	internal bool ShowsSettings
	{
		get { return !StripOnly && Rail > 0 && !Menu.IsEmpty && !Patch.IsEmpty && BottomFree; }
	}

	internal SectionLayout AsStripOnly()
	{
		SectionLayout c = (SectionLayout)MemberwiseClone();
		c.Origin = Origin ?? this;
		c.Dim = 1f;
		c.Modal = false;
		c.TopRow = null;
		c.StripOnly = true;
		c.SelectedTop = c.SelectedBottom = 0;
		c.Search = Rectangle.Empty;
		c.Menu = c.Patch = Rectangle.Empty;
		c.BottomFree = false;
		c.Composer = false;
		return c;
	}

	[DllImport("user32")] private static extern IntPtr GetWindowDC(IntPtr w);
	[DllImport("user32")] private static extern int ReleaseDC(IntPtr w, IntPtr dc);
	[DllImport("gdi32")] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int sx, int sy, uint rop);
	[DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr w);
	[DllImport("user32")] private static extern bool ClientToScreen(IntPtr w, ref Point p);

	// Remember what Telegram itself shows right under the top edge.
	internal void SampleTopRow(IntPtr window, Rectangle frame)
	{
		Native.Rect rect;
		if (!Native.GetWindowRect(window, out rect)) return;
		IntPtr dc = GetWindowDC(window);
		if (dc == IntPtr.Zero) return;
		try
		{
			int[] row = Block(dc, frame.Left - rect.Left, frame.Top - rect.Top + Top + 1, frame.Width, 1);
			if (row.Length == frame.Width) TopRow = row;
		}
		finally
		{
			ReleaseDC(window, dc);
		}
	}

	private static bool Ratio(int sample, int baseline, out float k)
	{
		k = 0f;
		float lo = float.MaxValue, hi = float.MinValue;
		for (int shift = 0; shift <= 16; shift += 8)
		{
			int b = (baseline >> shift) & 0xFF;
			if (b < 18) continue;
			float r = (float)((sample >> shift) & 0xFF) / b;
			lo = Math.Min(lo, r);
			hi = Math.Max(hi, r);
		}
		if (lo == float.MaxValue || hi - lo > 0.09f) return false;
		k = (lo + hi) / 2f;
		return true;
	}

	// While Telegram shows a layer (channel info, settings, a dialog) it darkens the
	// whole window evenly. Detect that so the overlay can darken along instead of
	// falling apart.
	internal static SectionLayout Dimmed(IntPtr window, Rectangle frame, SectionLayout basis)
	{
		if (basis == null || basis.StripOnly || basis.Rail <= 0 || basis.Split <= basis.Rail) return null;
		Native.Rect rect;
		if (!Native.GetWindowRect(window, out rect)) return null;
		IntPtr dc = GetWindowDC(window);
		if (dc == IntPtr.Zero) return null;
		try
		{
			int ox = frame.Left - rect.Left, oy = frame.Top - rect.Top;
			float s = basis.Scale;
			List<float> found = new List<float>();
			Point[] railPoints = { new Point(basis.Rail / 2, frame.Height - (int)(36f * s)), new Point(basis.Rail / 2, frame.Height - (int)(96f * s)) };
			Point[] listPoints = { new Point(basis.Split - (int)(4f * s), frame.Height / 2), new Point(basis.Split - (int)(4f * s), frame.Height - (int)(64f * s)) };
			foreach (Point p in railPoints)
			{
				int[] px = Block(dc, ox + p.X, oy + p.Y, 1, 1);
				float k;
				if (px.Length != 1 || !Ratio(px[0], basis.RailFill.ToArgb(), out k)) return null;
				found.Add(k);
			}
			foreach (Point p in listPoints)
			{
				int[] px = Block(dc, ox + p.X, oy + p.Y, 1, 1);
				float k;
				if (px.Length != 1 || !Ratio(px[0], basis.ListColor.ToArgb(), out k)) return null;
				found.Add(k);
			}
			float min = found.Min(), max = found.Max();
			if (max - min > 0.07f || min < 0.2f || max > 0.93f) return null;
			SectionLayout c = (SectionLayout)basis.MemberwiseClone();
			c.Origin = basis;
			c.Dim = (min + max) / 2f;
			c.Modal = true;
			c.TopRow = null;
			return c;
		}
		finally
		{
			ReleaseDC(window, dc);
		}
	}

	internal static int[] Block(IntPtr dc, int x, int y, int width, int height)
	{
		if (width < 1 || height < 1) return new int[0];
		using (Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb))
		{
			bool ok;
			using (Graphics g = Graphics.FromImage(bitmap))
			{
				IntPtr hdc = g.GetHdc();
				try { ok = BitBlt(hdc, 0, 0, width, height, dc, x, y, 0x00CC0020u); }
				finally { g.ReleaseHdc(hdc); }
			}
			if (!ok) return new int[0];
			BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
			try
			{
				int[] px = new int[width * height];
				for (int row = 0; row < height; row++)
					Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)row * data.Stride), px, row * width, width);
				return px;
			}
			finally
			{
				bitmap.UnlockBits(data);
			}
		}
	}

	private static int[] Band(IntPtr dc, int x, int y, int width, int height)
	{
		if (width < 1 || height < 1 || (width != 1 && height != 1)) return new int[0];
		return Block(dc, x, y, width, height);
	}

	internal static int Diff(int a, int b)
	{
		return Math.Max(Math.Abs((a & 0xFF) - (b & 0xFF)), Math.Max(Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF)), Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF))));
	}

	private static int Luma(int c)
	{
		return (((c >> 16) & 0xFF) * 3 + ((c >> 8) & 0xFF) * 6 + (c & 0xFF)) / 10;
	}

	private static int EndOf(int[] line, int start)
	{
		int i = start + 1;
		while (i < line.Length && Diff(line[start], line[i]) <= 2) i++;
		return i;
	}

	private static bool Family(int sample, Color target)
	{
		int r = (sample >> 16) & 0xFF;
		int g = (sample >> 8) & 0xFF;
		int b = sample & 0xFF;
		if (r >= target.R - 13 && r <= target.R + 31 && g >= target.G - 13 && g <= target.G + 30 && b >= target.B - 13 && b <= target.B + 30)
			return Math.Abs(b - r - (target.B - target.R)) < 13;
		return false;
	}

	private static int DetectSelection(int[] col, int top, int u, int baseColor, out int last)
	{
		last = 0;
		int sel = Color.FromArgb(Math.Min(255, ((baseColor >> 16) & 0xFF) + 27), Math.Min(255, ((baseColor >> 8) & 0xFF) + 28), Math.Min(255, (baseColor & 0xFF) + 35)).ToArgb();
		// The slate theme highlights the open chat in blue instead.
		if (Diff(baseColor, ListSlate.ToArgb()) <= 6) sel = SelectedSlate.ToArgb();
		int i = Math.Max(top, 0);
		while (i < col.Length)
		{
			if (Diff(col[i], sel) > 10)
			{
				i++;
				continue;
			}
			int start = i;
			while (i < col.Length && Diff(col[i], sel) <= 10) i++;
			if (i - start < u * 75 / 100 || i - start > u * 21 / 10) continue;
			last = i;
			return start;
		}
		return 0;
	}

	private static void LocateSearch(SectionLayout p, IntPtr dc, int ox, int oy, int baseColor)
	{
		int x = p.Rail + (p.Split - p.Rail) * 3 / 5;
		int height = (int)Math.Round(54f * p.Scale);
		int[] col = Band(dc, ox + x, oy + p.Top, 1, height);
		int top = 0, bottom = 0, fill = 0;
		for (int i = 2; i < col.Length / 2; i++)
		{
			if (Diff(col[i], baseColor) < 5) continue;
			int end = EndOf(col, i);
			if (end - i >= 15f * p.Scale && end < col.Length && Diff(col[end], baseColor) <= 6)
			{
				top = i;
				bottom = end;
				fill = col[i];
				break;
			}
		}
		if (bottom == 0) return;
		int[] row = Band(dc, ox + p.Rail, oy + p.Top + (top + bottom) / 2, p.Split - p.Rail, 1);
		int l = 0, r = row.Length - 1;
		while (l < r && Diff(row[l], fill) > 3) l++;
		while (r > l && Diff(row[r], fill) > 3) r--;
		if (r - l < 60f * p.Scale) return;
		p.Search = Rectangle.FromLTRB(p.Rail + l, p.Top + top, p.Rail + r + 1, p.Top + bottom);
		p.SearchFocused = !p.Generic && Diff(fill, baseColor) > 16;
	}

	// Finds the main-menu (hamburger) glyph at the top of the folder rail and
	// checks whether the bottom of the rail is free for a Settings button.
	private static void LocateMenu(SectionLayout p, IntPtr dc, int ox, int oy, int height, int rail)
	{
		float s = p.Scale;
		int x0 = (int)(6f * s);
		int w = p.Rail - 2 * x0;
		int y0 = p.Top + 1;
		int h = (int)(92f * s);
		if (w < 20 || h < 20) return;
		int[] px = Block(dc, ox + x0, oy + y0, w, h);
		if (px.Length != w * h) return;
		int glyphTop = -1, glyphBottom = -1, nextTop = -1, minX = int.MaxValue, maxX = -1, gap = 0, bright = 0, brightLuma = -1;
		int gapNeeded = Math.Max(3, (int)(4f * s));
		for (int y = 0; y < h; y++)
		{
			bool any = false;
			for (int x = 0; x < w; x++)
			{
				int c = px[y * w + x];
				if (Diff(c, rail) <= 42) continue;
				any = true;
				if (glyphTop >= 0 && glyphBottom >= 0) break;
				if (x < minX) minX = x;
				if (x > maxX) maxX = x;
				int lum = Luma(c);
				int hi = Math.Max((c >> 16) & 0xFF, Math.Max((c >> 8) & 0xFF, c & 0xFF));
				int lo = Math.Min((c >> 16) & 0xFF, Math.Min((c >> 8) & 0xFF, c & 0xFF));
				if (hi - lo > 45) continue;   // a coloured unread dot, not the glyph
				if (lum > brightLuma)
				{
					brightLuma = lum;
					bright = c;
				}
			}
			if (glyphTop < 0)
			{
				if (any) glyphTop = y;
			}
			else if (glyphBottom < 0)
			{
				if (any) gap = 0;
				else if (++gap >= gapNeeded) glyphBottom = y - gap + 1;
			}
			else if (any)
			{
				nextTop = y;
				break;
			}
		}
		if (glyphTop < 0 || glyphBottom < 0) return;
		int glyphH = glyphBottom - glyphTop;
		int glyphW = maxX - minX + 1;
		int center = x0 + (minX + maxX) / 2;
		if (glyphTop > 44f * s || glyphH < 6f * s || glyphH > 28f * s || glyphW < 10f * s || glyphW > 36f * s) return;
		if (Math.Abs(center - p.Rail / 2) > 14f * s) return;
		p.Menu = new Rectangle(x0 + minX, y0 + glyphTop, glyphW, glyphH);
		int patchBottom = y0 + glyphBottom + Math.Max((int)(10f * s), glyphTop);
		if (nextTop >= 0) patchBottom = Math.Min(patchBottom, y0 + nextTop - (int)(3f * s));
		patchBottom = Math.Max(patchBottom, y0 + glyphBottom + 2);
		int px0 = (int)(4f * s) + 1;
		p.Patch = Rectangle.FromLTRB(px0, p.Top, p.Rail - px0, patchBottom);
		p.RailNext = nextTop >= 0 ? y0 + nextTop : 0;
		if (bright != 0) p.IconColor = Color.FromArgb(bright | unchecked((int)0xFF000000));
		// Free space for the Settings button at the rail bottom?
		int bh = (int)(70f * s);
		int by = height - (int)(6f * s) - bh;
		int[] bottom = Block(dc, ox + x0, oy + by, w, bh);
		bool free = bottom.Length == w * bh && by > p.Menu.Bottom + 120f * s;
		for (int i = 0; free && i < bottom.Length; i++)
		{
			if (Diff(bottom[i], rail) > 14) free = false;
		}
		p.BottomFree = free;
	}

	// Height of the system caption above Telegram's client area, or 0.
	internal static int CaptionHeight(IntPtr window, Rectangle frame, float scale)
	{
		Point p = Point.Empty;
		ClientToScreen(window, ref p);
		int top = p.Y - frame.Top;
		return (top < 5 || top > 65f * scale) ? 0 : top;
	}

	internal static SectionLayout StripFor(IntPtr window, Rectangle frame)
	{
		float scale = Math.Max(0.75f, GetDpiForWindow(window) / 96f);
		int top = CaptionHeight(window, frame, scale);
		if (top < 14f * scale) return null;
		SectionLayout l = new SectionLayout();
		l.Top = top;
		l.HeaderTop = top;
		l.Scale = scale;
		l.ListColor = List;
		l.StripOnly = true;
		return l;
	}

	// Telegram's columns along one row just inside its top edge, whatever the
	// theme: [folder rail] list | chat header. List and header may share a colour;
	// then the 1px divider Telegram draws between them marks the split.
	private static bool Columns(int[] line, float scale, out int rail, out int split, out int railRgb, out int listRgb, out int headerRgb)
	{
		rail = split = railRgb = listRgb = headerRgb = 0;
		int sx = (int)(12f * scale);
		if (line.Length < 520f * scale) return false;
		int first = line[sx];
		int firstEnd = EndOf(line, sx);
		int step = Math.Max(3, (int)(3f * scale));
		int listStart;
		if (firstEnd >= 56f * scale && firstEnd <= 110f * scale)
		{
			listStart = firstEnd + step;
			if (listStart >= line.Length || Diff(first, line[listStart]) < 3) return false;
			rail = firstEnd;
			railRgb = first;
		}
		else if (firstEnd >= 200f * scale)
		{
			listStart = sx;
		}
		else
		{
			return false;
		}
		int listEnd = EndOf(line, listStart);
		if (listEnd - Math.Max(rail, sx) < 200f * scale || line.Length - listEnd < 300f * scale) return false;
		int headStart = listEnd + Math.Max(3, (int)(4f * scale));
		if (headStart >= line.Length) return false;
		int headEnd = EndOf(line, headStart);
		if (headEnd - headStart < 150f * scale) return false;
		int lc = line[listStart], hc = line[headStart];
		bool divider = false;
		for (int x = listEnd; x < headStart; x++)
		{
			if (Diff(line[x], lc) >= 3 && Diff(line[x], hc) >= 3) divider = true;
		}
		if (Diff(lc, hc) < 3 && !divider) return false;
		split = listEnd;
		listRgb = lc;
		headerRgb = hc;
		return true;
	}

	// The folder rail alone (for when list and chat header look identical along
	// the top row): returns its right edge, or 0.
	private static int RailOnly(int[] line, float scale, out int railRgb)
	{
		railRgb = 0;
		int sx = (int)(12f * scale);
		if (line.Length < 520f * scale) return 0;
		int first = line[sx];
		int firstEnd = EndOf(line, sx);
		int listStart = firstEnd + Math.Max(3, (int)(3f * scale));
		if (firstEnd < 56f * scale || firstEnd > 110f * scale || listStart >= line.Length || Diff(first, line[listStart]) < 3) return 0;
		railRgb = first;
		return firstEnd;
	}

	// The list/chat split from below the top: the chat column's horizontal edges
	// (header shadow, pinned or player bar) start exactly where the list ends.
	private static int SplitBelow(IntPtr dc, int ox, int oy, int width, int top, int from, float scale)
	{
		int margin = (int)(30f * scale);
		int y0 = top + (int)(36f * scale) - 1;
		int rows = (int)(115f * scale);
		int[] px = Block(dc, ox, oy + y0, width, rows);
		if (px.Length != width * rows) return 0;
		int[] line = new int[width], above = new int[width];
		for (int r = 1; r < rows; r++)
		{
			Array.Copy(px, (r - 1) * width, above, 0, width);
			Array.Copy(px, r * width, line, 0, width);
			int xr = width - margin;
			int c = line[xr];
			int x = xr;
			while (x > 0 && Diff(line[x - 1], c) <= 2) x--;
			if (x < from + 200f * scale || x > width - 300f * scale) continue;
			int edge = 0, samples = 0;
			for (int k = x + 2; k < xr; k += 7)
			{
				samples++;
				if (Diff(above[k], line[k]) >= 3) edge++;
			}
			if (samples < 20 || edge * 10 < samples * 9) continue;
			if (Diff(line[x - Math.Max(3, (int)(3f * scale))], c) < 3) continue;
			return x;
		}
		return 0;
	}

	// Left edge of the row of icons at the right end of the chat header, or 0.
	private static int HeaderIcons(IntPtr dc, int ox, int oy, Rectangle frame, float scale, int split, int cy, int headerRgb)
	{
		int span = (int)(300f * scale);
		int x0 = Math.Max(split + (int)(180f * scale), frame.Width - span);
		int w = frame.Width - (int)(4f * scale) - x0;
		int h = (int)(20f * scale);
		if (w < 40 || h < 6) return 0;
		int[] px = Block(dc, ox + x0, oy + cy - h / 2, w, h);
		if (px.Length != w * h) return 0;
		int gapMax = (int)(30f * scale);
		int left = -1, lastInk = -1;
		for (int x = w - 1; x >= 0; x--)
		{
			bool ink = false;
			for (int y = 0; y < h && !ink; y++)
			{
				if (Diff(px[y * w + x], headerRgb) > 45) ink = true;
			}
			if (!ink)
			{
				if (lastInk >= 0 && lastInk - x > gapMax) break;
				continue;
			}
			lastInk = x;
			left = x;
		}
		if (left < 0 || w - left < 14f * scale) return 0;
		return x0 + left;
	}

	// Telegram's compose bar: a flat strip along the bottom with its attach (left)
	// or voice/send (right) icon. Absent when no chat is open.
	private static bool ComposerShown(IntPtr dc, int ox, int oy, Rectangle frame, float scale, int split)
	{
		int x0 = split + (int)(50f * scale), x1 = frame.Width - (int)(60f * scale);
		if (x1 - x0 < 60) return true;
		int[] row = Band(dc, ox + x0, oy + frame.Height - Math.Max(3, (int)(5f * scale)), x1 - x0, 1);
		if (row.Length != x1 - x0) return true;
		int bg = row[row.Length / 2];
		foreach (int c in row)
		{
			if (Diff(c, bg) > 4) return false;
		}
		int size = (int)(28f * scale);
		int yb = frame.Height - (int)(38f * scale);
		foreach (int x in new[] { split + (int)(9f * scale), frame.Width - (int)(37f * scale) })
		{
			int[] px = Block(dc, ox + x, oy + yb, size, size);
			if (px.Length != size * size) continue;
			int ink = 0;
			foreach (int c in px)
			{
				if (Diff(c, bg) > 40) ink++;
			}
			if (ink >= 12 && ink < size * size / 2) return true;
		}
		return false;
	}

	// The chat background: the commonest colour over a sparse grid of the chat
	// area (messages cover less of it than the background does). Painted under
	// the floating header and compose controls instead of a bar.
	private static int[] SampleBackdrop(IntPtr dc, int ox, int oy, int split, int width, int headerBottom, int barTop, float scale, out long key)
	{
		key = 0;
		int w = width - split;
		int y0 = headerBottom + (int)(50f * scale), y1 = barTop - (int)(3f * scale);
		if (w < 100 || y1 - y0 < 60) return null;
		int step = Math.Max(6, (int)(12f * scale));
		Dictionary<int, int> count = new Dictionary<int, int>();
		Dictionary<int, long[]> sum = new Dictionary<int, long[]>();
		int total = 0;
		for (int y = y0; y <= y1; y += step)
		{
			int[] line = Band(dc, ox + split, oy + y, w, 1);
			if (line.Length != w) return null;
			for (int x = 2; x < w - 2; x += 4)
			{
				int c = line[x];
				int bin = (((c >> 16) & 0xFF) >> 3) << 10 | (((c >> 8) & 0xFF) >> 3) << 5 | ((c & 0xFF) >> 3);
				int n;
				count.TryGetValue(bin, out n);
				count[bin] = n + 1;
				long[] acc;
				if (!sum.TryGetValue(bin, out acc)) sum[bin] = acc = new long[3];
				acc[0] += (c >> 16) & 0xFF;
				acc[1] += (c >> 8) & 0xFF;
				acc[2] += c & 0xFF;
				total++;
			}
		}
		if (total == 0) return null;
		int best = -1, bestCount = 0;
		foreach (KeyValuePair<int, int> kv in count)
		{
			if (kv.Value > bestCount)
			{
				best = kv.Key;
				bestCount = kv.Value;
			}
		}
		if (best < 0 || bestCount * 4 < total) return null;
		long[] s = sum[best];
		int color = unchecked((int)0xFF000000) | (int)(s[0] / bestCount) << 16 | (int)(s[1] / bestCount) << 8 | (int)(s[2] / bestCount);
		key = best + 1;
		int[] result = new int[w];
		for (int x = 0; x < w; x++) result[x] = color;
		return result;
	}

	// Telegram's accent colour: the commonest strong colour in the folder rail
	// (active folder, unread badges).
	private static Color AccentIn(IntPtr dc, int ox, int oy, int rail, int top, int height, float scale, Color fallback)
	{
		int x0 = (int)(8f * scale), w = rail - 2 * x0;
		int y0 = top + (int)(50f * scale), h = height - y0 - (int)(80f * scale);
		if (w < 10 || h < 60) return fallback;
		int[] px = Block(dc, ox + x0, oy + y0, w, h);
		if (px.Length != w * h) return fallback;
		int[] count = new int[12];
		long[] sr = new long[12], sg = new long[12], sb = new long[12];
		for (int i = 0; i < px.Length; i += 2)
		{
			int c = px[i];
			int rr = (c >> 16) & 0xFF, gg = (c >> 8) & 0xFF, bb = c & 0xFF;
			int hi = Math.Max(rr, Math.Max(gg, bb)), lo = Math.Min(rr, Math.Min(gg, bb));
			if (hi - lo < 70 || hi < 90) continue;
			float hue;
			if (hi == rr) hue = 60f * (((gg - bb) / (float)(hi - lo) + 6f) % 6f);
			else if (hi == gg) hue = 60f * ((bb - rr) / (float)(hi - lo) + 2f);
			else hue = 60f * ((rr - gg) / (float)(hi - lo) + 4f);
			int bin = Math.Min(11, (int)(hue / 30f));
			count[bin]++;
			sr[bin] += rr;
			sg[bin] += gg;
			sb[bin] += bb;
		}
		int best = 0;
		for (int i = 1; i < 12; i++)
		{
			if (count[i] > count[best]) best = i;
		}
		if (count[best] < 25) return fallback;
		return Color.FromArgb((int)(sr[best] / count[best]), (int)(sg[best] / count[best]), (int)(sb[best] / count[best]));
	}

	// The rail and list edges found at the top must run down the window too.
	private static bool Confirm(IntPtr dc, int ox, int oy, Rectangle frame, float scale, int rail, int split)
	{
		int[] ys = { frame.Height * 45 / 100, frame.Height * 65 / 100, frame.Height - (int)(90f * scale) };
		int d = Math.Max(2, (int)(2f * scale));
		int splitHits = 0, railHits = 0;
		foreach (int y in ys)
		{
			int[] a = Band(dc, ox + split - d, oy + y, 2 * d + 1, 1);
			if (a.Length == 2 * d + 1 && (Diff(a[0], a[d]) >= 2 || Diff(a[0], a[2 * d]) >= 3)) splitHits++;
			if (rail <= 0) continue;
			int[] b = Band(dc, ox + rail - d - 1, oy + y, 2 * d + 3, 1);
			if (b.Length == 2 * d + 3 && Diff(b[0], b[2 * d + 2]) >= 3) railHits++;
		}
		return splitHits >= 2 && (rail <= 0 || railHits >= 2);
	}

	// The open chat's highlight for any theme: the most distinct row-sized band.
	private static int DetectSelectionAny(int[] col, int top, int u, int baseColor, out int last)
	{
		last = 0;
		int best = 0, bestDiff = 23;
		int i = Math.Max(top, 0);
		while (i < col.Length)
		{
			int d = Diff(col[i], baseColor);
			if (d <= bestDiff)
			{
				i++;
				continue;
			}
			int start = i, c = col[i];
			while (i < col.Length && Diff(col[i], c) <= 10) i++;
			int len = i - start;
			if (len >= u * 75 / 100 && len <= u * 21 / 10)
			{
				best = start;
				bestDiff = d;
				last = i;
			}
		}
		return best;
	}

	internal static SectionLayout Read(IntPtr window, Rectangle frame, out string info)
	{
		info = "";
		Native.Rect rect;
		if (!Native.GetWindowRect(window, out rect) || frame.Width < 300 || frame.Height < 240) return null;
		IntPtr dc = GetWindowDC(window);
		if (dc == IntPtr.Zero) return null;
		try
		{
			int ox = frame.Left - rect.Left;
			int oy = frame.Top - rect.Top;
			Point client = Point.Empty;
			ClientToScreen(window, ref client);
			float scale = Math.Max(0.75f, GetDpiForWindow(window) / 96f);
			int unit = Math.Max(42, (int)Math.Round(54f * scale));
			int clientTop = client.Y - frame.Top;
			bool clientKnown = clientTop >= 0 && clientTop <= 65f * scale;
			if (!clientKnown) clientTop = (int)Math.Round(31f * scale);
			int width = frame.Width - 3;
			// Rows inside Telegram's client area only (never the system caption): right
			// under its top edge, or under Telegram's own title bar when it draws one.
			int t31 = clientTop + (int)(31f * scale), t25 = clientTop + (int)(25f * scale);
			int[] rows = clientKnown
				? new[] { clientTop + 2, clientTop + 4, clientTop + 1, t31 + 2, t25 + 1 }
				: new[] { clientTop + 2, clientTop + 4, clientTop, (int)(31f * scale) + 2, (int)(25f * scale) + 1, 4 };
			int[] tops = clientKnown
				? new[] { clientTop, clientTop, clientTop, t31, t25 }
				: null;
			int listRgb = 0, headerRgb = 0, rail = 0, split = 0, top = 0, railRgb = RailColor.ToArgb();
			bool found = false, generic = false;
			foreach (int row in rows)
			{
				int[] line = Band(dc, ox, oy + row, width, 1);
				if (line.Length < 200) continue;
				int sx = (int)(12f * scale);
				int first = line[sx];
				int firstEnd = EndOf(line, sx);
				bool hasRail = firstEnd >= (int)(37f * scale) && firstEnd <= (int)(160f * scale) && IsRail(first);
				int listStart = hasRail ? firstEnd + 3 : (int)(12f * scale);
				if (listStart + 45 >= line.Length) continue;
				int listEnd = EndOf(line, listStart);
				if (!IsList(line[listStart]) || listEnd - listStart < 45f * scale) continue;
				if (listEnd + 20 >= line.Length && frame.Width <= 820f * scale)
				{
					bool headerOnly = !hasRail && Exactly(line[listStart], Header, HeaderSlate);
					bool listOnly = Exactly(line[listStart], List, ListSlate);
					if (headerOnly || listOnly)
					{
						rail = hasRail ? firstEnd : 0;
						split = headerOnly ? 0 : frame.Width;
						listRgb = headerOnly ? List.ToArgb() : line[listStart];
						headerRgb = headerOnly ? line[listStart] : Header.ToArgb();
						top = Math.Max(0, row - 2);
						if (hasRail) railRgb = first;
						found = true;
						break;
					}
				}
				if (listEnd + 20 < line.Length && Diff(line[listStart], line[listEnd + 8]) >= 3 && IsHeader(line[listEnd + 8]) && EndOf(line, listEnd + 8) - listEnd >= 16f * scale && (!hasRail || Diff(first, line[listStart]) >= 3))
				{
					rail = hasRail ? firstEnd : 0;
					split = listEnd;
					listRgb = line[listStart];
					headerRgb = line[listEnd + 8];
					top = Math.Max(0, row - 2);
					if (hasRail) railRgb = first;
					found = true;
					break;
				}
			}
			if (!found)
			{
				// Any other Telegram theme: find the columns by their shape instead of
				// by known colours, then confirm them further down the window.
				for (int i = 0; i < rows.Length && !found; i++)
				{
					int[] line = Band(dc, ox, oy + rows[i], width, 1);
					int r0, s0, rr, lr, hr;
					if (!Columns(line, scale, out r0, out s0, out rr, out lr, out hr))
					{
						// List and header identical along the top: find the split lower down.
						// (Only with a folder rail in this row: that proves it is the top of
						// Telegram's panels and not a title bar of its own.)
						r0 = RailOnly(line, scale, out rr);
						if (r0 <= 0 || line.Length < width) continue;
						int rowTop = tops != null ? tops[i] : Math.Max(0, rows[i] - 2);
						s0 = SplitBelow(dc, ox, oy, width, rowTop, r0, scale);
						if (s0 <= 0) continue;
						int ls = r0 + Math.Max(3, (int)(3f * scale));
						lr = line[ls];
						hr = line[Math.Min(line.Length - 1, s0 + Math.Max(3, (int)(4f * scale)))];
						if (EndOf(line, ls) < s0 - 2) continue;
					}
					if (!Confirm(dc, ox, oy, frame, scale, r0, s0)) continue;
					rail = r0;
					split = s0;
					railRgb = r0 > 0 ? rr : RailColor.ToArgb();
					listRgb = lr;
					headerRgb = hr;
					top = tops != null ? tops[i] : Math.Max(0, rows[i] - 2);
					found = generic = true;
				}
			}
			if (!found)
			{
				info = "No confirmed pane boundaries (client top " + clientTop + ").";
				return null;
			}
			SectionLayout p = new SectionLayout();
			p.Top = top;
			p.Rail = rail;
			p.Split = split;
			p.Scale = scale;
			p.Generic = generic;
			p.ListColor = Color.FromArgb(listRgb | unchecked((int)0xFF000000));
			p.RailFill = Color.FromArgb(railRgb | unchecked((int)0xFF000000));
			p.HeaderFill = Color.FromArgb(headerRgb | unchecked((int)0xFF000000));
			int last = 0, selectionAccent = 0;
			if (split - rail > 60f * scale)
			{
				LocateSearch(p, dc, ox, oy, listRgb);
				int[] probes = { rail + (int)(4f * scale), split - (int)(4f * scale), rail + (int)(8f * scale), split - (int)(16f * scale) };
				foreach (int x in probes)
				{
					int[] col = Band(dc, ox + x, oy, 1, frame.Height);
					p.SelectedTop = generic ? DetectSelectionAny(col, top + unit, unit, listRgb, out last) : DetectSelection(col, top + unit, unit, listRgb, out last);
					if (p.SelectedTop > 0)
					{
						// A coloured highlight is the theme's accent.
						int c = col[Math.Min(col.Length - 1, p.SelectedTop + 3)];
						int hi = Math.Max((c >> 16) & 0xFF, Math.Max((c >> 8) & 0xFF, c & 0xFF));
						int lo = Math.Min((c >> 16) & 0xFF, Math.Min((c >> 8) & 0xFF, c & 0xFF));
						if (hi - lo >= 60 && hi >= 90) selectionAccent = c;
						break;
					}
				}
			}
			p.SelectedBottom = last;
			if (rail > 0) LocateMenu(p, dc, ox, oy, frame.Height, railRgb);
			int hx = Math.Min(frame.Width - (int)(80f * scale), split + Math.Max((int)(150f * scale), (frame.Width - split) * 2 / 3));
			int[] hcol = Band(dc, ox + hx, oy, 1, frame.Height);
			p.HeaderTop = top;
			if (frame.Width - split > 100f * scale && hcol.Length > top + 2 * unit)
			{
				int edge = 0;
				for (int k = top + unit / 2; k < top + unit * 6 / 5; k++)
				{
					if (Diff(hcol[k], headerRgb) > 4)
					{
						edge = k;
						break;
					}
				}
				if (edge > 0 && edge - top < unit * 4 / 5 && Diff(hcol[edge + 5], headerRgb) <= 3) p.HeaderTop = edge + 1;
				int limit = p.HeaderBottom = Math.Min(hcol.Length - 2, p.HeaderTop + unit);
				bool headerEdge = false;
				for (int k = p.HeaderTop + unit * 4 / 5; k <= Math.Min(hcol.Length - 2, limit + unit / 5); k++)
				{
					// (Some themes only darken the header's lower edge by 4-5 levels.)
					if (Diff(hcol[k], headerRgb) > 3)
					{
						p.HeaderBottom = k;
						headerEdge = true;
						break;
					}
				}
				p.Composer = Diff(hcol[frame.Height - 12], headerRgb) < 22;
				// No chat open ("Select a chat to start messaging"): no compose bar.
				if (p.Composer) p.Composer = ComposerShown(dc, ox, oy, frame, scale, split);
				if (p.Composer)
				{
					// Walk up both outer edges of the compose area until Telegram's
					// background changes: that is where the (possibly multi-line) box starts.
					int inset = Math.Max(1, (int)(3f * scale));
					int[] leftCol = Band(dc, ox + split + inset, oy, 1, frame.Height);
					int[] rightCol = Band(dc, ox + frame.Width - 1 - inset, oy, 1, frame.Height);
					if (leftCol.Length == frame.Height && rightCol.Length == frame.Height)
					{
						int y = frame.Height - 3;
						int composeBg = rightCol[y];
						int stopAt = Math.Max(p.HeaderBottom + (int)(60f * scale), frame.Height - (int)(440f * scale));
						while (y > stopAt && Diff(leftCol[y], composeBg) <= 6 && Diff(rightCol[y], composeBg) <= 6) y--;
						int boxTop = y + 1;
						if (frame.Height - boxTop >= 40f * scale) p.ComposerTop = boxTop;
					}
				}
				// Telegram's header icons (search, discussion, side panel, more...), from the right.
				p.ToolsLeft = HeaderIcons(dc, ox, oy, frame, scale, split, (p.HeaderTop + p.HeaderBottom) / 2, headerRgb);
				// Right edge of the chat title text, so the empty part of the header can drag the window.
				int tx0 = split + (int)(8f * scale);
				int tx1 = p.ToolsLeft > split ? p.ToolsLeft - (int)(12f * scale) : frame.Width - (int)(150f * scale);
				int ty0 = p.HeaderTop + (int)(8f * scale);
				int ty1 = p.HeaderBottom - (int)(8f * scale);
				if (frame.Width - split > 260f * scale && tx1 - tx0 > 40 && ty1 - ty0 > 6)
				{
					int tw = tx1 - tx0, th = ty1 - ty0, right = -1;
					int[] blk = Block(dc, ox + tx0, oy + ty0, tw, th);
					if (blk.Length == tw * th)
					{
						for (int x = tw - 1; x >= 0 && right < 0; x--)
						{
							for (int y = 0; y < th; y++)
							{
								if (Diff(blk[y * tw + x], headerRgb) > 60)
								{
									right = x;
									break;
								}
							}
						}
					}
					if (right >= 0) p.HeaderText = tx0 + right + 1;
				}
				// A real chat header has a title and a lower edge; the empty chat
				// background shown when no chat is open has neither.
				p.HeaderValid = headerEdge && p.HeaderText > 0;
				if (p.Composer || p.HeaderValid)
				{
					int barTop = frame.Height - (int)(47f * scale);
					if (p.ComposerTop > 0 && p.ComposerTop < barTop) barTop = p.ComposerTop;
					long key;
					p.Backdrop = SampleBackdrop(dc, ox, oy, split, frame.Width, p.HeaderBottom, barTop, scale, out key);
					p.BackdropKey = key;
				}
			}
			if (selectionAccent != 0) p.Accent = Color.FromArgb(selectionAccent | unchecked((int)0xFF000000));
			else if (rail > 0) p.Accent = AccentIn(dc, ox, oy, rail, top, frame.Height, scale, p.Accent);
			info = string.Format("top {0}, rail {1}, list end {2}, selected {3}-{4}, header {5}-{6}, composer {7}, search {8}, menu {9}, patch {10}, settings room {11}, title end {12}, by {13}, colours rail {14:X6} list {15:X6} header {16:X6}", top, rail, split, p.SelectedTop, last, p.HeaderTop, p.HeaderBottom, p.Composer, p.Search, p.Menu, p.Patch, p.BottomFree, p.HeaderText, generic ? "shape" : "palette", railRgb & 0xFFFFFF, listRgb & 0xFFFFFF, headerRgb & 0xFFFFFF);
			return p;
		}
		finally
		{
			ReleaseDC(window, dc);
		}
	}
}

// Shared plumbing for per-pixel-alpha overlay windows.
internal abstract class LayerForm : Form
{
	[StructLayout(LayoutKind.Sequential, Pack = 1)]
	private struct Blend
	{
		public byte op;
		public byte flags;
		public byte alpha;
		public byte format;
	}

	private struct DibHeader
	{
		public uint size;
		public int width;
		public int height;
		public ushort planes;
		public ushort bpp;
		public uint compression;
		public uint bytes;
		public int xpm;
		public int ypm;
		public uint used;
		public uint important;
	}

	[DllImport("user32")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point point, ref Size size, IntPtr memory, ref Point origin, uint key, ref Blend blend, uint flags);
	[DllImport("user32")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point point, IntPtr size, IntPtr memory, IntPtr origin, uint key, IntPtr blend, uint flags);
	[DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
	[DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
	[DllImport("gdi32")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref DibHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);
	[DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
	[DllImport("gdi32")] private static extern bool DeleteObject(IntPtr item);
	[DllImport("kernel32", EntryPoint = "RtlMoveMemory")] private static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr length);

	private readonly bool clickThrough;
	protected Point placed = new Point(int.MinValue, int.MinValue);
	private int suspendedUntil;
	private bool suspended;

	// Hide for a moment (so a replayed click reaches Telegram underneath).
	internal void Suspend(int ms)
	{
		HideLayer();
		suspended = true;
		suspendedUntil = Environment.TickCount + ms;
	}

	protected bool Suspended
	{
		get
		{
			if (suspended && Environment.TickCount - suspendedUntil >= 0) suspended = false;
			return suspended;
		}
	}

	protected LayerForm(bool passClicks, string title)
	{
		clickThrough = passClicks;
		FormBorderStyle = FormBorderStyle.None;
		ShowInTaskbar = false;
		AutoScaleMode = AutoScaleMode.None;
		StartPosition = FormStartPosition.Manual;
		Text = title;
	}

	protected override CreateParams CreateParams
	{
		get
		{
			CreateParams cp = base.CreateParams;
			cp.Style = int.MinValue;
			cp.ExStyle = (cp.ExStyle & ~0x40000) | 0x80000 | 0x8000000 | 0x80 | (clickThrough ? 0x20 : 0);
			cp.ClassStyle |= 0x8;
			return cp;
		}
	}

	protected override bool ShowWithoutActivation { get { return true; } }

	internal bool IsShown
	{
		get { return IsHandleCreated && Native.IsWindowVisible(Handle); }
	}

	protected override void WndProc(ref Message m)
	{
		switch (m.Msg)
		{
			case 0x84:
				if (clickThrough)
				{
					m.Result = new IntPtr(-1);
					return;
				}
				break;
			case 0x21:
				m.Result = new IntPtr(3);
				return;
			case 0x200:
			case 0x201:
			case 0x202:
			case 0x203:
			case 0x204:
			case 0x205:
			case 0x2A3:
				if (!clickThrough)
				{
					Mouse(m.Msg, new Point((short)(m.LParam.ToInt64() & 0xFFFF), (short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
					m.Result = IntPtr.Zero;
					return;
				}
				break;
		}
		base.WndProc(ref m);
	}

	protected virtual void Mouse(int msg, Point p)
	{
	}

	protected bool Upload(Bitmap image, Point point)
	{
		Size size = image.Size;
		Point origin = Point.Empty;
		IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
		if (dc == IntPtr.Zero) return false;
		DibHeader header = new DibHeader { size = 40u, width = size.Width, height = -size.Height, planes = 1, bpp = 32 };
		IntPtr bits;
		IntPtr dib = CreateDIBSection(dc, ref header, 0u, out bits, IntPtr.Zero, 0u);
		IntPtr old = IntPtr.Zero;
		if (dib == IntPtr.Zero)
		{
			DeleteDC(dc);
			return false;
		}
		try
		{
			old = SelectObject(dc, dib);
			BitmapData data = image.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
			try
			{
				for (int y = 0; y < size.Height; y++)
					CopyMemory(new IntPtr(bits.ToInt64() + (long)y * size.Width * 4), new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), new UIntPtr((uint)(size.Width * 4)));
			}
			finally
			{
				image.UnlockBits(data);
			}
			Blend blend = new Blend { alpha = 255, format = 1 };
			bool ok = UpdateLayeredWindow(Handle, IntPtr.Zero, ref point, ref size, dc, ref origin, 0u, ref blend, 2u);
			if (ok) placed = point;
			return ok;
		}
		finally
		{
			if (old != IntPtr.Zero) SelectObject(dc, old);
			DeleteObject(dib);
			DeleteDC(dc);
		}
	}

	internal void HideLayer()
	{
		if (IsHandleCreated && Native.IsWindowVisible(Handle)) Native.ShowWindow(Handle, 0);
	}

	protected IntPtr Stack(IntPtr below, Point pos)
	{
		Native.StackAbove(Handle, below, pos, pos != placed || !Native.IsWindowVisible(Handle));
		placed = pos;
		return Handle;
	}

	protected static GraphicsPath Round(RectangleF r, float radius)
	{
		GraphicsPath path = new GraphicsPath();
		float d = Math.Min(Math.Min(r.Width, r.Height), radius * 2f);
		if (d <= 1f)
		{
			path.AddRectangle(r);
			return path;
		}
		path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
		path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
		path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
		path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
		path.CloseFigure();
		return path;
	}
}

internal sealed class SectionEdges : LayerForm
{
	private Rectangle frame;
	private string key = "";
	private SectionLayout layout;
	private long nextScan;
	private long lastSizeChange = -100000;
	private bool wasLive;
	internal string LayoutInfo = "Waiting for pane geometry.";

	internal SectionEdges() : base(true, "Fjord Glass Section Edges")
	{
	}

	internal SectionLayout Current { get { return layout; } }

	internal void RescanSoon(long now)
	{
		nextScan = Math.Min(nextScan, now + 40);
	}

	// Forget everything (the window frame changed shape under us).
	internal void Reset()
	{
		Park();
		lastSizeChange = -100000;
		wasLive = false;
	}

	private static void Rim(Graphics g, RectangleF outer, RectangleF inner, float radius, Color fill, Color rim, float scale)
	{
		if (inner.Width < 4f * scale || inner.Height < 4f * scale) return;
		using (GraphicsPath hole = Round(inner, radius))
		using (GraphicsPath ring = new GraphicsPath(FillMode.Alternate))
		using (SolidBrush brush = new SolidBrush(fill))
		using (Pen pen = new Pen(rim, Math.Max(0.8f, scale)))
		{
			ring.AddRectangle(outer);
			ring.AddPath(hole, false);
			g.FillPath(brush, ring);
			g.DrawPath(pen, hole);
		}
	}

	private static RectangleF Inset(RectangleF r, float x, float y)
	{
		r.Inflate(-x, -y);
		return r;
	}

	internal static readonly Color FrameFill = Color.FromArgb(242, 47, 49, 63);
	internal static readonly Color PillGround = Color.FromArgb(242, 50, 53, 68);

	// Gutters and capsule grounds are a shade lighter than Telegram's own
	// rail / header colours, whatever theme is active.
	private static Color Lift(Color c, float k, int alpha)
	{
		return Color.FromArgb(alpha, Math.Min(255, (int)Math.Round(c.R * k)), Math.Min(255, (int)Math.Round(c.G * k)), Math.Min(255, (int)Math.Round(c.B * k)));
	}

	private static Color FrameFor(SectionLayout p)
	{
		return Lift(p.Rail > 0 ? p.RailFill : p.ListColor, 1.07f, 242);
	}

	// Cards share the window's corner centre (concentric, like macOS sidebars).
	private static float CardRadius(SectionLayout p, float gut)
	{
		return p.Corner >= 16f * p.Scale ? p.Corner - gut : 22f * p.Scale;
	}

	private static Color PillFor(SectionLayout p)
	{
		return Lift(p.HeaderFill, 1.09f, 242);
	}

	internal static Color Dimmed(Color c, float k)
	{
		if (k >= 0.999f) return c;
		return Color.FromArgb(c.A, (int)(c.R * k), (int)(c.G * k), (int)(c.B * k));
	}

	// Rounded-top shape used for the glass sheen (no clipping needed).
	private static GraphicsPath TopCap(RectangleF r, float radius, float height)
	{
		GraphicsPath path = new GraphicsPath();
		float d = Math.Min(Math.Min(r.Width, r.Height), radius * 2f);
		float h = Math.Min(r.Height, Math.Max(height, d / 2f));
		if (d <= 1f)
		{
			path.AddRectangle(new RectangleF(r.X, r.Y, r.Width, h));
			return path;
		}
		path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
		path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
		path.AddLine(r.Right, r.Top + d / 2f, r.Right, r.Top + h);
		path.AddLine(r.Right, r.Top + h, r.Left, r.Top + h);
		path.CloseFigure();
		return path;
	}

	// Subtle "liquid glass": a soft sheen at the top and a rim that is bright on
	// top and fades down the sides.
	internal static void Glass(Graphics g, RectangleF inner, float radius, float scale, float sheenHeight, int sheenAlpha, int rimTop, int rimBottom, float falloff, float dim)
	{
		if (inner.Width < 4f * scale || inner.Height < 4f * scale) return;
		sheenAlpha = (int)(sheenAlpha * dim);
		rimTop = (int)(rimTop * dim);
		rimBottom = (int)(rimBottom * dim);
		if (sheenAlpha > 0 && sheenHeight > 2f)
		{
			float h = Math.Min(inner.Height, sheenHeight);
			using (GraphicsPath cap = TopCap(inner, radius, h))
			using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(inner.X, inner.Y - 1f, inner.Width, Math.Max(h, Math.Min(inner.Height, radius)) + 2f), Color.FromArgb(sheenAlpha, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
				g.FillPath(b, cap);
		}
		using (GraphicsPath shape = Round(inner, radius))
		using (LinearGradientBrush rb = new LinearGradientBrush(RectangleF.Inflate(inner, 1f, 1f), Color.FromArgb(rimTop, 238, 242, 255), Color.FromArgb(rimBottom, 196, 202, 228), LinearGradientMode.Vertical))
		{
			if (falloff > 0f && falloff < 1f)
			{
				Blend blend = new Blend(3);
				blend.Factors = new float[] { 0f, 0.85f, 1f };
				blend.Positions = new float[] { 0f, falloff, 1f };
				rb.Blend = blend;
			}
			using (Pen pen = new Pen(rb, Math.Max(1f, scale)))
				g.DrawPath(pen, shape);
		}
	}

	private static void Ground(Graphics g, RectangleF outer, Brush brush, params GraphicsPath[] holes)
	{
		using (GraphicsPath ring = new GraphicsPath(FillMode.Alternate))
		{
			ring.AddRectangle(outer);
			foreach (GraphicsPath hole in holes) ring.AddPath(hole, false);
			g.FillPath(brush, ring);
		}
	}

	private static void Ground(Graphics g, RectangleF outer, Color fill, params GraphicsPath[] holes)
	{
		using (GraphicsPath ring = new GraphicsPath(FillMode.Alternate))
		using (SolidBrush brush = new SolidBrush(fill))
		{
			ring.AddRectangle(outer);
			foreach (GraphicsPath hole in holes) ring.AddPath(hole, false);
			g.FillPath(brush, ring);
		}
	}

	// The chat background continued under floating controls (see SampleBackdrop),
	// as a brush laid out in frame coordinates; null when unknown.
	private static TextureBrush BackdropBrush(SectionLayout p, RectangleF chat, int alpha)
	{
		int cols = (int)Math.Round(chat.Width);
		if (p.Backdrop == null || cols <= 0 || p.Backdrop.Length < cols) return null;
		using (Bitmap strip = new Bitmap(cols, 1, PixelFormat.Format32bppArgb))
		{
			for (int x = 0; x < cols; x++)
				strip.SetPixel(x, 0, Color.FromArgb(alpha, SectionEdges.Dimmed(Color.FromArgb(p.Backdrop[x]), p.Dim)));
			TextureBrush tb = new TextureBrush(strip, WrapMode.Tile);
			tb.TranslateTransform(chat.Left, 0f);
			return tb;
		}
	}

	private static void Card(Graphics g, RectangleF outer, RectangleF inner, float radius, Brush ground, float scale, bool tall, float dim)
	{
		if (inner.Width < 4f * scale || inner.Height < 4f * scale) return;
		using (GraphicsPath hole = Round(inner, radius)) Ground(g, outer, ground, hole);
		if (tall) Glass(g, inner, radius, scale, 90f * scale, 10, 84, 18, Math.Min(0.9f, 70f * scale / inner.Height), dim);
		else Glass(g, inner, radius, scale, inner.Height * 0.55f, 14, 96, 26, 0.9f, dim);
	}

	// A rounded card: frame-coloured gutter around it plus the glass finish.
	private static void Card(Graphics g, RectangleF outer, RectangleF inner, float radius, Color fill, float scale, bool tall, float dim)
	{
		if (inner.Width < 4f * scale || inner.Height < 4f * scale) return;
		using (GraphicsPath hole = Round(inner, radius)) Ground(g, outer, Dimmed(fill, dim), hole);
		if (tall) Glass(g, inner, radius, scale, 90f * scale, 10, 84, 18, Math.Min(0.9f, 70f * scale / inner.Height), dim);
		else Glass(g, inner, radius, scale, inner.Height * 0.55f, 14, 96, 26, 0.9f, dim);
	}

	internal static void Panels(Graphics g, Size sz, SectionLayout p)
	{
		float scale = p.Scale;
		float dim = p.Dim;
		float gut = 5f * scale;
		float top = p.PanelTop;
		float bottom = sz.Height - 1;
		if (p.StripOnly) return;
		if (p.Rail > 0)
		{
			RectangleF railRect = RectangleF.FromLTRB(0f, top, p.Rail, bottom);
			Card(g, railRect, Inset(railRect, gut, gut), CardRadius(p, gut), FrameFor(p), scale, true, dim);
		}
		RectangleF listRect = RectangleF.FromLTRB(p.Rail, top, p.Split, bottom);
		Card(g, listRect, Inset(listRect, gut, gut), CardRadius(p, gut), FrameFor(p), scale, true, dim);
		if (!p.Search.IsEmpty)
		{
			RectangleF r = Inset(p.Search, 0.5f, 0.5f);
			if (p.SearchFocused)
			{
				using (GraphicsPath path = Round(r, r.Height / 2f))
				using (Pen pen = new Pen(Dimmed(Color.FromArgb(173, 158, 145, 187), dim), Math.Max(1f, scale)))
					g.DrawPath(pen, path);
			}
			else
			{
				Glass(g, r, r.Height / 2f, scale, r.Height * 0.5f, 8, 120, 46, 0.9f, dim);
			}
		}
		if (p.SelectedTop > p.Top + 1 + 18f * scale && p.SelectedBottom < bottom - gut && (p.TabTop <= 0 || p.SelectedBottom <= p.TabTop))
		{
			RectangleF sel = RectangleF.FromLTRB(listRect.Left + gut + 1f, p.SelectedTop, listRect.Right - gut - 1f, p.SelectedBottom);
			RectangleF selInner = Inset(sel, 2.5f * scale, 1.7f * scale);
			using (GraphicsPath hole = Round(selInner, 14f * scale)) Ground(g, sel, Color.FromArgb(255, Dimmed(p.ListColor, dim)), hole);
			Glass(g, selInner, 14f * scale, scale, 0f, 0, 70, 20, 0.9f, dim);
		}
		RectangleF chat = RectangleF.FromLTRB(p.Split, top, sz.Width, bottom);
		if (chat.Width > 100f * scale)
		{
			// Capsules are centred on Telegram's own title/buttons, not on the bar.
			float headTop = Math.Max(p.Top + 1, p.HeaderTop);
			float capTop = Math.Max(p.Top, p.HeaderTop) + 3f * scale;
			float capBottom = p.HeaderBottom - 6f * scale;
			if (p.HeaderValid && capBottom - capTop > 20f * scale && p.HeaderBottom - headTop < 82f * scale)
			{
				float tools = p.Tools(chat.Width);
				RectangleF title = RectangleF.FromLTRB(chat.Left, top, chat.Right - tools, p.HeaderBottom);
				RectangleF actions = RectangleF.FromLTRB(title.Right, top, chat.Right, p.HeaderBottom);
				RectangleF titleInner = RectangleF.FromLTRB(title.Left + gut, capTop, title.Right - gut, capBottom);
				RectangleF actionsInner = RectangleF.FromLTRB(actions.Left + gut, capTop, actions.Right - gut, capBottom);
				// Like Telegram for macOS: the header capsules float over the chat
				// background instead of sitting on a bar.
				using (TextureBrush back = BackdropBrush(p, chat, Native.GlassAlpha))
				{
					if (back != null)
					{
						Card(g, title, titleInner, titleInner.Height / 2f, back, scale, false, dim);
						Card(g, actions, actionsInner, actionsInner.Height / 2f, back, scale, false, dim);
					}
					else
					{
						Card(g, title, titleInner, titleInner.Height / 2f, PillFor(p), scale, false, dim);
						Card(g, actions, actionsInner, actionsInner.Height / 2f, PillFor(p), scale, false, dim);
					}
				}
			}
			if (p.Composer && !p.Modal && chat.Width > 200f * scale)
			{
				// Round attach / send buttons centred on Telegram's own icons and a capsule
				// field that starts early enough to keep the text caret clear of its edge.
				float barTop = sz.Height - 47f * scale;
				if (p.ComposerTop > 0 && p.ComposerTop < barTop) barTop = p.ComposerTop;
				RectangleF bar = RectangleF.FromLTRB(chat.Left, barTop, chat.Right, bottom);
				// Buttons stay on the bottom row while the text field grows upward.
				float cy = (sz.Height - 47f * scale + bottom) / 2f;
				float dia = 34f * scale;
				RectangleF attach = new RectangleF(chat.Left + 23f * scale - dia / 2f, cy - dia / 2f, dia, dia);
				RectangleF voice = new RectangleF(chat.Right - 24.5f * scale - dia / 2f, cy - dia / 2f, dia, dia);
				RectangleF field = RectangleF.FromLTRB(attach.Right + 3.5f * scale, bar.Top + gut, voice.Left - 3.5f * scale, bar.Bottom - gut);
				float fieldRadius = Math.Min(field.Height / 2f, 19.5f * scale);
				using (GraphicsPath a = new GraphicsPath())
				using (GraphicsPath v = new GraphicsPath())
				using (GraphicsPath f = Round(field, fieldRadius))
				{
					a.AddEllipse(attach);
					v.AddEllipse(voice);
					// Like Telegram for macOS: no bar, the controls float over the chat
					// background (continued from the chat area above).
					using (TextureBrush back = BackdropBrush(p, chat, Native.GlassAlpha))
					{
						if (back != null) Ground(g, bar, back, a, f, v);
						else Ground(g, bar, Dimmed(PillFor(p), dim), a, f, v);
					}
				}
				Glass(g, attach, dia / 2f, scale, dia * 0.55f, 14, 96, 26, 0.9f, dim);
				Glass(g, field, fieldRadius, scale, Math.Min(field.Height * 0.55f, 24f * scale), 12, 96, 26, 0.9f, dim);
				Glass(g, voice, dia / 2f, scale, dia * 0.55f, 14, 96, 26, 0.9f, dim);
			}
			using (SolidBrush b = new SolidBrush(Dimmed(FrameFor(p), dim)))
				g.FillRectangle(b, chat.Left, top, Math.Max(1f, 2f * scale), bottom - top);
		}
	}

	// Thin glass edge around the whole window (brighter at the top).
	internal static void WindowEdge(Graphics g, Size sz, float scale, float corner, float dim)
	{
		RectangleF r = new RectangleF(0.5f, 0.5f, sz.Width - 1f, sz.Height - 1f);
		using (GraphicsPath edge = Round(r, corner))
		using (LinearGradientBrush b = new LinearGradientBrush(RectangleF.Inflate(r, 1f, 1f), Color.FromArgb((int)(70 * dim), 255, 255, 255), Color.FromArgb((int)(16 * dim), 255, 255, 255), LinearGradientMode.Vertical))
		{
			Blend blend = new Blend(3);
			blend.Factors = new float[] { 0f, 0.9f, 1f };
			blend.Positions = new float[] { 0f, Math.Min(0.5f, 90f * scale / Math.Max(1f, r.Height)), 1f };
			b.Blend = blend;
			using (Pen pen = new Pen(b, Math.Max(1f, scale))) g.DrawPath(pen, edge);
		}
	}

	// White specular highlight like macOS glass windows: bright along the whole
	// top edge and around both top corners, then fading out down the sides.
	internal static void TopShine(Graphics g, Size sz, float scale, float corner, float dim)
	{
		int width = sz.Width;
		float r = Math.Max(0f, corner);
		if (width < 4f * r + 8f) return;
		float fade = Math.Min(64f * scale, Math.Max(8f, sz.Height / 3f));
		float y = 0.5f * Math.Max(1f, scale);
		float reach = r + fade;
		using (GraphicsPath line = new GraphicsPath())
		{
			line.AddLine(y, reach, y, r + y);
			if (r >= 1f) line.AddArc(y, y, 2f * r, 2f * r, 180f, 90f);
			line.AddLine(r + y, y, width - r - y, y);
			if (r >= 1f) line.AddArc(width - 2f * r - y, y, 2f * r, 2f * r, 270f, 90f);
			line.AddLine(width - y, r + y, width - y, reach);
			using (LinearGradientBrush lb = new LinearGradientBrush(new RectangleF(0, -1f, width, reach + 2f), Color.FromArgb((int)(205 * dim), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
			{
				Blend blend = new Blend(3);
				blend.Factors = new float[] { 0f, 0.2f, 1f };
				blend.Positions = new float[] { 0f, Math.Min(0.9f, (r + 2f) / (reach + 2f)), 1f };
				lb.Blend = blend;
				using (Pen pen = new Pen(lb, Math.Max(1.2f, 1.2f * scale))) g.DrawPath(pen, line);
			}
		}
		float glow = 7f * scale;
		using (LinearGradientBrush gb = new LinearGradientBrush(new RectangleF(0, 0.5f, width, glow + 1f), Color.FromArgb((int)(30 * dim), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
			g.FillRectangle(gb, r * 0.6f, 1f, width - 1.2f * r, glow);
	}

	// Telegram's and the backdrop's window regions are aliased; make the last few
	// pixels inside each rounded corner opaque here, with an anti-aliased outer
	// edge, so the corner reads as one smooth curve.
	internal static void SolidCorners(Bitmap bmp, float radius, float band, Color fallback)
	{
		int r = (int)Math.Ceiling(radius) + 1;
		int w = bmp.Width, h = bmp.Height;
		if (w < 2 * r || h < 2 * r) return;
		int fb = fallback.ToArgb() & 0xFFFFFF;
		BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
		try
		{
			int[] row = new int[w];
			for (int pass = 0; pass < 2; pass++)
			{
				for (int i = 0; i < r; i++)
				{
					int y = pass == 0 ? i : h - 1 - i;
					IntPtr line = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
					Marshal.Copy(line, row, 0, w);
					for (int j = 0; j < r; j++)
					{
						float dx = radius - (j + 0.5f), dy = radius - (i + 0.5f);
						if (dx < 0f || dy < 0f) continue;
						float dist = (float)Math.Sqrt(dx * dx + dy * dy);
						if (dist < radius - band) continue;
						float cover = Math.Max(0f, Math.Min(1f, radius - dist + 0.5f));
						for (int side = 0; side < 2; side++)
						{
							int x = side == 0 ? j : w - 1 - j;
							int px = row[x];
							int a = (px >> 24) & 0xFF;
							int rgb;
							if (a < 8) rgb = fb;
							else
							{
								int rr = Math.Min(255, ((px >> 16) & 0xFF) * 255 / a);
								int gg = Math.Min(255, ((px >> 8) & 0xFF) * 255 / a);
								int bb = Math.Min(255, (px & 0xFF) * 255 / a);
								rgb = (rr << 16) | (gg << 8) | bb;
							}
							int na = (int)Math.Round(255f * cover);
							row[x] = (na << 24) | ((((rgb >> 16) & 0xFF) * na / 255) << 16) | ((((rgb >> 8) & 0xFF) * na / 255) << 8) | ((rgb & 0xFF) * na / 255);
						}
					}
					Marshal.Copy(row, 0, line, w);
				}
			}
		}
		finally
		{
			bmp.UnlockBits(data);
		}
	}

	internal static Bitmap Draw(Size sz, SectionLayout p)
	{
		Bitmap bitmap = new Bitmap(sz.Width, sz.Height, PixelFormat.Format32bppPArgb);
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			if (p.Corner > 0.5f)
			{
				using (GraphicsPath clip = Round(new RectangleF(0.5f, 0.5f, sz.Width - 1f, sz.Height - 1f), p.Corner))
					g.SetClip(clip);
			}
			Panels(g, sz, p);
			g.ResetClip();
		}
		if (p.Corner > 0.5f && !p.StripOnly) SolidCorners(bitmap, p.Corner, Math.Max(2.25f, 2.25f * p.Scale) + Native.RegionPull, Dimmed(FrameFor(p), p.Dim));
		using (Graphics g = Graphics.FromImage(bitmap))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			WindowEdge(g, sz, p.Scale, p.Corner, p.Dim);
			TopShine(g, sz, p.Scale, p.Corner, p.Dim);
		}
		return bitmap;
	}

	// `underlay` places whatever sits between Telegram and these edges (the lifted
	// folder rail) and returns the window to stack above; it gets null when the
	// edges go away.
	internal void Follow(IntPtr target, Rectangle bounds, long now, bool live, bool frameless, int corner, Func<SectionLayout, IntPtr> underlay)
	{
		bool resized = frame.Size != bounds.Size;
		if ((long)bounds.Width * bounds.Height > 14000000)
		{
			Park();
			if (underlay != null) underlay(null);
			return;
		}
		if (resized) lastSizeChange = now;
		live = live || now - lastSizeChange < 160;
		bool scan = layout == null || now >= nextScan;
		if (live && layout != null)
		{
			// While the window is being resized keep the last confirmed panel
			// geometry (it is anchored to the left/top edges) instead of reading
			// half-painted pixels; drop to the title strip if it no longer fits.
			if (!layout.StripOnly && layout.Split > bounds.Width - 120f * layout.Scale) layout = layout.AsStripOnly();
			scan = false;
		}
		else if (wasLive)
		{
			scan = true;
		}
		wasLive = live;
		if (scan)
		{
			SectionLayout fresh = SectionLayout.Read(target, bounds, out LayoutInfo);
			if (fresh != null)
			{
				layout = fresh;
				nextScan = now + 300;
			}
			else
			{
				// Telegram is showing something we can't read (a dimmed layer such as
				// channel info or settings, the main menu, ...): keep the frame steady.
				SectionLayout basis = layout == null ? null : (layout.Origin ?? layout);
				if (basis != null && basis.StripOnly) basis = null;
				SectionLayout dimmed = basis == null ? null : SectionLayout.Dimmed(target, bounds, basis);
				if (dimmed != null)
				{
					layout = dimmed;
				}
				else if (basis != null)
				{
					layout = basis.AsStripOnly();
					layout.SampleTopRow(target, bounds);
				}
				else
				{
					SectionLayout strip = SectionLayout.StripFor(target, bounds);
					if (strip == null && layout != null && layout.StripOnly && frameless)
					{
						layout = layout.AsStripOnly();
						layout.SampleTopRow(target, bounds);
					}
					else
					{
						layout = strip;
					}
				}
				nextScan = now + 250;
			}
		}
		if (layout == null)
		{
			if (underlay != null) underlay(null);
			HideLayer();
			frame = bounds;
			key = "";
			return;
		}
		layout.Frameless = frameless && !layout.HasStrip;
		layout.Corner = corner;
		IntPtr under = underlay == null ? target : underlay(layout);
		string signature = layout.Signature + "|" + bounds.Size;
		if (key != signature || !IsShown)
		{
			using (Bitmap image = Draw(bounds.Size, layout))
			{
				if (!Upload(image, bounds.Location))
				{
					HideLayer();
					key = "";
					return;
				}
			}
			key = signature;
		}
		Stack(under, bounds.Location);
		frame = bounds;
	}

	internal void Park()
	{
		HideLayer();
		frame = Rectangle.Empty;
		key = "";
		layout = null;
		nextScan = 0L;
	}
}

// Opaque title strip that replaces the Windows caption: panels continue to the
// top edge, "Chats" sits above the search box, and the hamburger slot is blanked.
internal sealed class TitleBand : LayerForm
{
	private readonly DesktopFrost frost;
	private string key = "";

	internal TitleBand(DesktopFrost wallpaper) : base(true, "Fjord Glass Title")
	{
		frost = wallpaper;
	}

	internal new void Invalidate()
	{
		key = "";
	}

	private static int ColumnColor(SectionLayout p, int x)
	{
		if (p.StripOnly && p.TopRow != null && x >= 0 && x < p.TopRow.Length) return p.TopRow[x] & 0xFFFFFF;
		Color c;
		if (p.Rail > 0 && x < p.Rail) c = p.RailFill;
		else if (p.Split > 0 && x < p.Split) c = p.ListColor;
		else if (p.Split == 0 && p.Rail == 0 && p.StripOnly) c = p.ListColor;
		else c = p.HeaderFill;
		return SectionEdges.Dimmed(c, p.Dim).ToArgb() & 0xFFFFFF;
	}

	internal static Bitmap Render(Size frameSize, SectionLayout p, Func<int, int, int> glassAt)
	{
		bool patch = p.ShowsSettings && !p.Lifted;
		// Cover the caption/top border plus Telegram's first client row (it paints
		// a dark 1px line there).
		int cover = p.Top + 1;
		int height = Math.Max(cover, patch ? p.Patch.Bottom : 0);
		int width = frameSize.Width;
		Bitmap bmp = new Bitmap(width, Math.Max(1, height), PixelFormat.Format32bppPArgb);
		BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
		try
		{
			int[] row = new int[width];
			for (int y = 0; y < bmp.Height; y++)
			{
				for (int x = 0; x < width; x++)
				{
					bool fill = y < cover || (patch && p.Patch.Contains(x, y));
					if (!fill)
					{
						row[x] = 0;
						continue;
					}
					int tg = ColumnColor(p, x);
					int glass = glassAt == null ? (DesktopFrost.Base.ToArgb() & 0xFFFFFF) : glassAt(x, y);
					row[x] = unchecked((int)0xFF000000) | GlassSampler.Over(tg, glass);
				}
				Marshal.Copy(row, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), width);
			}
		}
		finally
		{
			bmp.UnlockBits(data);
		}
		using (Graphics g = Graphics.FromImage(bmp))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			using (Region clip = new Region(new Rectangle(0, 0, width, cover)))
			{
				if (patch) clip.Union(p.Patch);
				g.Clip = clip;
				SectionEdges.Panels(g, frameSize, p);
				SectionEdges.WindowEdge(g, frameSize, p.Scale, p.Corner, p.Dim);
				SectionEdges.TopShine(g, frameSize, p.Scale, p.Corner, p.Dim);
			}
			g.ResetClip();
			float s = p.Scale;
			if (p.HasStrip && p.Split - p.Rail > 150f * s)
			{
				g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
				using (Font font = new Font("Segoe UI Semibold", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
				using (SolidBrush brush = new SolidBrush(Color.FromArgb(236, 238, 245)))
				using (StringFormat sf = new StringFormat())
				{
					sf.Alignment = StringAlignment.Center;
					sf.LineAlignment = StringAlignment.Center;
					RectangleF area = new RectangleF(p.Rail, 0, p.Split - p.Rail, p.Top + 1f * s);
					g.DrawString("Chats", font, brush, area, sf);
				}
			}
		}
		RoundTopCorners(bmp, p.Corner);
		return bmp;
	}

	// Match the window's rounded top corners (cheaper and more robust than a path clip).
	private static void RoundTopCorners(Bitmap bmp, float radius)
	{
		int r = (int)Math.Ceiling(radius);
		if (r < 1 || bmp.Width < 2 * r) return;
		// The band can be shorter than the corner (only a few rows when the folders
		// are lifted): round whatever rows it has.
		int rows = Math.Min(r, bmp.Height);
		BitmapData data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, rows), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
		try
		{
			int[] row = new int[bmp.Width];
			for (int y = 0; y < rows; y++)
			{
				IntPtr line = new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride);
				Marshal.Copy(line, row, 0, row.Length);
				for (int x = 0; x < r; x++)
				{
					float dx = radius - (x + 0.5f), dy = radius - (y + 0.5f);
					float cover = Math.Max(0f, Math.Min(1f, radius - (float)Math.Sqrt(dx * dx + dy * dy) + 0.5f));
					row[x] = Scale(row[x], cover);
					row[bmp.Width - 1 - x] = Scale(row[bmp.Width - 1 - x], cover);
				}
				Marshal.Copy(row, 0, line, row.Length);
			}
		}
		finally
		{
			bmp.UnlockBits(data);
		}
	}

	private static int Scale(int premultiplied, float k)
	{
		if (k >= 1f) return premultiplied;
		int a = (int)(((premultiplied >> 24) & 0xFF) * k);
		int rr = (int)(((premultiplied >> 16) & 0xFF) * k);
		int gg = (int)(((premultiplied >> 8) & 0xFF) * k);
		int bb = (int)((premultiplied & 0xFF) * k);
		return (a << 24) | (rr << 16) | (gg << 8) | bb;
	}

	internal IntPtr Follow(Rectangle frame, SectionLayout p, IntPtr below)
	{
		if (p == null || !(p.HasStrip || p.Frameless))
		{
			Park();
			return below;
		}
		if (Suspended) return below;
		string signature = p.Signature + "|" + frame + "|" + Native.GlassAlpha;
		if (key != signature || !IsShown)
		{
			bool patch = p.ShowsSettings && !p.Lifted;
			int height = Math.Max(p.Top + 1, patch ? p.Patch.Bottom : 0);
			GlassSampler glass = new GlassSampler(frost, new Rectangle(frame.X, frame.Y, frame.Width, height));
			using (Bitmap image = Render(frame.Size, p, (x, y) => glass.At(frame.X + x, frame.Y + y)))
			{
				if (!Upload(image, frame.Location))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, frame.Location);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
	}
}

// macOS traffic lights: close / minimize / zoom.
internal sealed class MacButtons : LayerForm
{
	private IntPtr target;
	private string key = "";
	private int hover = -1;
	private int pressed = -1;
	private bool inside;
	private bool tracking;
	private bool active;
	private float scale = 1f;
	private Size size;
	private int centerY;
	private int originX;
	private Rectangle slot;
	private int slotCenter;

	[DllImport("user32")] private static extern bool TrackMouseEvent(ref TrackInfo info);
	[DllImport("user32")] private static extern IntPtr SetCapture(IntPtr w);
	[DllImport("user32")] private static extern bool ReleaseCapture();

	[StructLayout(LayoutKind.Sequential)]
	internal struct TrackInfo
	{
		public int size;
		public uint flags;
		public IntPtr window;
		public uint hover;
	}

	internal MacButtons() : base(false, "Fjord Glass Window Buttons")
	{
	}

	// Circles sit at x = 18/36/54 dip from the window's left edge (macOS spacing).
	private static float FrameX(int i, float s)
	{
		return (float)Math.Round((17f + 18f * i) * s);
	}

	private int CenterX(int i)
	{
		return (int)FrameX(i, scale) - originX;
	}

	internal bool HasSlot
	{
		get { return !slot.IsEmpty; }
	}

	internal void Forget()
	{
		slot = Rectangle.Empty;
	}

	private int Index(Point p)
	{
		float r = 9.5f * scale;
		for (int i = 0; i < 3; i++)
		{
			float dx = p.X - CenterX(i), dy = p.Y - centerY;
			if (dx * dx + dy * dy <= r * r) return i;
		}
		return -1;
	}

	internal static Bitmap Render(Size size, float s, int cy, bool colored, bool glyphs, int pressed, int originX)
	{
		Bitmap bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
		using (Graphics g = Graphics.FromImage(bmp))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
				g.FillRectangle(catcher, 0, 0, size.Width, size.Height);
			Color[] fill = { Color.FromArgb(255, 95, 87), Color.FromArgb(254, 188, 46), Color.FromArgb(40, 200, 64) };
			Color[] ring = { Color.FromArgb(224, 68, 62), Color.FromArgb(222, 161, 35), Color.FromArgb(26, 171, 41) };
			Color[] mark = { Color.FromArgb(140, 20, 16), Color.FromArgb(150, 90, 0), Color.FromArgb(10, 100, 20) };
			float rad = 6f * s;
			for (int i = 0; i < 3; i++)
			{
				float cx = FrameX(i, s) - originX;
				Color f = colored ? fill[i] : Color.FromArgb(78, 81, 96);
				Color r = colored ? ring[i] : Color.FromArgb(96, 99, 115);
				if (pressed == i) f = ControlPaint.Dark(f, 0.15f);
				RectangleF c = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
				using (SolidBrush b = new SolidBrush(f)) g.FillEllipse(b, c);
				using (Pen p = new Pen(r, Math.Max(0.8f, 0.6f * s))) g.DrawEllipse(p, Inset(c, 0.3f * s));
				if (!glyphs) continue;
				using (Pen p = new Pen(mark[i], Math.Max(1.1f, 1.25f * s)))
				using (SolidBrush b = new SolidBrush(mark[i]))
				{
					float k = 2.6f * s;
					if (i == 0)
					{
						g.DrawLine(p, cx - k, cy - k, cx + k, cy + k);
						g.DrawLine(p, cx - k, cy + k, cx + k, cy - k);
					}
					else if (i == 1)
					{
						g.DrawLine(p, cx - 3.3f * s, cy, cx + 3.3f * s, cy);
					}
					else
					{
						float t = 3.2f * s;
						g.FillPolygon(b, new[] { new PointF(cx - t, cy - t), new PointF(cx + 1.4f * s, cy - t), new PointF(cx - t, cy + 1.4f * s) });
						g.FillPolygon(b, new[] { new PointF(cx + t, cy + t), new PointF(cx - 1.4f * s, cy + t), new PointF(cx + t, cy - 1.4f * s) });
					}
				}
			}
		}
		return bmp;
	}

	private static RectangleF Inset(RectangleF r, float d)
	{
		r.Inflate(-d, -d);
		return r;
	}

	internal IntPtr Follow(IntPtr window, Rectangle frame, SectionLayout p, IntPtr below, bool isActive)
	{
		if (p == null)
		{
			Park();
			return below;
		}
		if (Suspended) return below;
		target = window;
		active = isActive;
		scale = p.Scale;
		Rectangle area;
		int cy;
		if (p.HasStrip)
		{
			// Classic mode: lights live in the (covered) Windows caption.
			int top = Math.Max(1, (int)(4f * scale));
			area = new Rectangle(2, top, (int)(76f * scale) - 2, Math.Max(1, p.Top - top));
			cy = p.Top / 2;
		}
		else if (p.Frameless)
		{
			// No caption: lights take the hamburger's slot at the top of the folder rail,
			// and keep their own spot in the top-left corner whatever Telegram shows.
			if (!p.StripOnly && p.ShowsSettings)
			{
				// With the folders lifted, only the strip above them stays ours.
				slot = p.Lifted ? Rectangle.FromLTRB(p.Patch.Left, p.Patch.Top, p.Patch.Right, Math.Max(p.Patch.Top + (int)(14f * p.Scale), p.LiftTop - 1)) : p.Patch;
				slotCenter = (int)Math.Round(16f * p.Scale);
			}
			if (slot.IsEmpty)
			{
				int px0 = (int)(4f * p.Scale) + 1;
				slot = Rectangle.FromLTRB(px0, Math.Max(0, p.Top), px0 + (int)(63f * p.Scale), Math.Max(0, p.Top) + (int)(18f * p.Scale));
				slotCenter = (int)Math.Round(16f * p.Scale);
			}
			area = slot;
			cy = slotCenter;
		}
		else
		{
			Park();
			return below;
		}
		originX = area.X;
		size = area.Size;
		centerY = cy - area.Y;
		Point pos = new Point(frame.X + area.X, frame.Y + area.Y);
		string signature = string.Join("|", new object[] { size, scale, centerY, originX, inside, pressed });
		if (key != signature || !IsShown || pos != placed)
		{
			using (Bitmap image = Render(size, scale, centerY, true, inside, pressed, originX))
			{
				if (!Upload(image, pos))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	private void Redraw()
	{
		if (!IsShown) return;
		using (Bitmap image = Render(size, scale, centerY, true, inside, pressed, originX)) Upload(image, placed);
		key = "";
	}

	protected override void Mouse(int msg, Point p)
	{
		switch (msg)
		{
			case 0x200:
				if (!tracking)
				{
					TrackInfo t = new TrackInfo { size = Marshal.SizeOf(typeof(TrackInfo)), flags = 2, window = Handle };
					tracking = TrackMouseEvent(ref t);
				}
				int h = Index(p);
				if (!inside || h != hover)
				{
					inside = true;
					hover = h;
					Redraw();
				}
				break;
			case 0x2A3:
				tracking = false;
				inside = false;
				hover = -1;
				Redraw();
				break;
			case 0x201:
			case 0x203:
				pressed = Index(p);
				if (pressed < 0)
				{
					if (target == IntPtr.Zero) break;
					if (msg == 0x203) Native.ToggleZoom(target);
					else Native.BeginDrag(target);
					break;
				}
				SetCapture(Handle);
				Redraw();
				break;
			case 0x202:
				ReleaseCapture();
				if (pressed < 0) break;
				int i = Index(p);
				int was = pressed;
				pressed = -1;
				Redraw();
				if (i >= 0 && i == was && target != IntPtr.Zero)
				{
					if (i == 0) Native.SysCommand(target, 0xF060);
					else if (i == 1) Native.SysCommand(target, 0xF020);
					else Native.SysCommand(target, Native.IsZoomed(target) ? 0xF120 : 0xF030);
				}
				break;
		}
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		inside = false;
		pressed = -1;
	}
}

// Covers Windows' own (invisible) caption buttons under the title strip so a
// stray click there drags/zooms like a mac title bar instead of closing Telegram.
internal sealed class CaptionGuard : LayerForm
{
	private IntPtr target;
	private string probeKey = "";
	private Rectangle area;
	private string key = "";

	internal CaptionGuard() : base(false, "Fjord Glass Caption Guard")
	{
	}

	private static bool IsButton(int hit)
	{
		return hit == 3 || hit == 8 || hit == 9 || hit == 20 || hit == 21;
	}

	// Find the native caption buttons on the right side of the caption row.
	private Rectangle Probe(IntPtr window, Rectangle frame, SectionLayout p)
	{
		int y = frame.Top + p.Top / 2;
		int step = Math.Max(2, (int)(2f * p.Scale));
		int limit = frame.Right - (int)(320f * p.Scale);
		int left = -1;
		int misses = 0;
		for (int x = frame.Right - 1; x > limit; x -= step)
		{
			int hit = Native.HitTest(window, new Point(x, y));
			if (hit == -999) return Rectangle.Empty;
			if (IsButton(hit))
			{
				left = x;
				misses = 0;
			}
			else if (left >= 0 && ++misses > (int)(12f * p.Scale))
			{
				break;
			}
		}
		if (left < 0) return Rectangle.Empty;
		int top = Math.Max(1, (int)(4f * p.Scale));
		return Rectangle.FromLTRB(left - frame.Left - step, top, frame.Width, p.Top);
	}

	internal IntPtr Follow(IntPtr window, Rectangle frame, SectionLayout p, IntPtr below, bool sizing)
	{
		if (p == null || !p.HasStrip)
		{
			Park();
			return below;
		}
		target = window;
		string pk = frame.Size + "|" + p.Top + "|" + Native.IsZoomed(window);
		if (pk != probeKey && !sizing)
		{
			area = Probe(window, frame, p);
			probeKey = pk;
		}
		if (area.Width < 4 || area.Height < 4)
		{
			HideLayer();
			return below;
		}
		Point pos = new Point(frame.X + area.X, frame.Y + area.Y);
		string signature = area.Size.ToString();
		if (key != signature || !IsShown)
		{
			using (Bitmap bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb))
			{
				using (Graphics g = Graphics.FromImage(bmp))
				using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
					g.FillRectangle(catcher, 0, 0, bmp.Width, bmp.Height);
				if (!Upload(bmp, pos))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	protected override void Mouse(int msg, Point p)
	{
		if (target == IntPtr.Zero) return;
		if (msg == 0x203) Native.ToggleZoom(target);
		else if (msg == 0x201) Native.BeginDrag(target);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		probeKey = "";
	}
}

// Edge handles that take over from the invisible resize borders once the window
// is clipped to its rounded shape (left, right, bottom and the bottom corners).
internal sealed class ResizeHandles : IDisposable
{
	private sealed class Grip : LayerForm
	{
		private readonly int edge;
		private IntPtr target;
		private string key = "";

		internal Grip(int wmsz, Cursor cursor) : base(false, "Fjord Glass Resize")
		{
			edge = wmsz;
			Cursor = cursor;
		}

		internal IntPtr Follow(IntPtr window, Rectangle area, IntPtr below)
		{
			if (area.Width < 2 || area.Height < 2)
			{
				Park();
				return below;
			}
			target = window;
			string signature = area.Size.ToString();
			if (key != signature || !IsShown)
			{
				using (Bitmap bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb))
				{
					using (Graphics g = Graphics.FromImage(bmp))
					using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
						g.FillRectangle(catcher, 0, 0, bmp.Width, bmp.Height);
					if (!Upload(bmp, area.Location))
					{
						Park();
						return below;
					}
				}
				key = signature;
			}
			return Stack(below, area.Location);
		}

		protected override void Mouse(int msg, Point p)
		{
			if (target != IntPtr.Zero && msg == 0x201) Native.BeginSize(target, edge);
		}

		internal void Park()
		{
			HideLayer();
			key = "";
		}
	}

	private readonly Grip left = new Grip(1, Cursors.SizeWE);
	private readonly Grip right = new Grip(2, Cursors.SizeWE);
	private readonly Grip bottom = new Grip(6, Cursors.SizeNS);
	private readonly Grip bottomLeft = new Grip(7, Cursors.SizeNESW);
	private readonly Grip bottomRight = new Grip(8, Cursors.SizeNWSE);

	internal IntPtr Follow(IntPtr window, Rectangle frame, bool on, int corner, float scale, IntPtr below)
	{
		if (!on)
		{
			Park();
			return below;
		}
		int o = (int)Math.Round(6f * scale), i = (int)Math.Round(2f * scale);
		int c = Math.Max(corner, (int)(10f * scale)), ci = (int)Math.Round(8f * scale);
		below = left.Follow(window, new Rectangle(frame.Left - o, frame.Top + c, o + i, frame.Height - 2 * c), below);
		below = right.Follow(window, new Rectangle(frame.Right - i, frame.Top + c, o + i, frame.Height - 2 * c), below);
		below = bottom.Follow(window, new Rectangle(frame.Left + c, frame.Bottom - i, frame.Width - 2 * c, o + i), below);
		below = bottomLeft.Follow(window, Rectangle.FromLTRB(frame.Left - o, frame.Bottom - c, frame.Left + ci, frame.Bottom + o), below);
		below = bottomRight.Follow(window, Rectangle.FromLTRB(frame.Right - ci, frame.Bottom - c, frame.Right + o, frame.Bottom + o), below);
		return below;
	}

	internal void Park()
	{
		left.Park();
		right.Park();
		bottom.Park();
		bottomLeft.Park();
		bottomRight.Park();
	}

	public void Dispose()
	{
		left.Dispose();
		right.Dispose();
		bottom.Dispose();
		bottomLeft.Dispose();
		bottomRight.Dispose();
	}
}

// Invisible strip along the top edge (frameless mode): press-and-drag moves the
// window, double-click zooms. The outermost pixels stay a resize border.
internal sealed class DragStrip : LayerForm
{
	private IntPtr target;
	private string key = "";

	internal DragStrip() : base(false, "Fjord Glass Top Grip")
	{
	}

	internal IntPtr Follow(IntPtr window, Rectangle frame, Rectangle area, IntPtr below)
	{
		if (area.Width < 20 || area.Height < 3)
		{
			Park();
			return below;
		}
		target = window;
		Point pos = new Point(frame.X + area.X, frame.Y + area.Y);
		string signature = area.Size.ToString();
		if (key != signature || !IsShown)
		{
			using (Bitmap bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb))
			{
				using (Graphics g = Graphics.FromImage(bmp))
				using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
					g.FillRectangle(catcher, 0, 0, bmp.Width, bmp.Height);
				if (!Upload(bmp, pos))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	protected override void Mouse(int msg, Point p)
	{
		if (target == IntPtr.Zero) return;
		if (msg == 0x203) Native.ToggleZoom(target);
		else if (msg == 0x201) Native.BeginDrag(target);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
	}
}

// Invisible catchers over the empty gaps between our panels: dragging there
// moves the window, a double-click zooms it. Pixels outside the gaps are fully
// transparent, so clicks there go straight through.
internal sealed class GapGrips : LayerForm
{
	private IntPtr target;
	private string key = "";

	internal GapGrips() : base(false, "Fjord Glass Gaps")
	{
	}

	internal IntPtr Follow(IntPtr window, Rectangle frame, List<Rectangle> gaps, IntPtr below)
	{
		if (gaps == null || gaps.Count == 0)
		{
			Park();
			return below;
		}
		Rectangle box = gaps[0];
		foreach (Rectangle r in gaps) box = Rectangle.Union(box, r);
		if (box.Width < 3 || box.Height < 3)
		{
			Park();
			return below;
		}
		target = window;
		Point pos = new Point(frame.X + box.X, frame.Y + box.Y);
		string signature = string.Join(";", gaps.Select(r => r.ToString()).ToArray());
		if (key != signature || !IsShown)
		{
			using (Bitmap bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format32bppPArgb))
			{
				using (Graphics g = Graphics.FromImage(bmp))
				using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
				{
					foreach (Rectangle r in gaps) g.FillRectangle(catcher, r.X - box.X, r.Y - box.Y, r.Width, r.Height);
				}
				if (!Upload(bmp, pos))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	protected override void Mouse(int msg, Point p)
	{
		if (target == IntPtr.Zero) return;
		if (msg == 0x203) Native.ToggleZoom(target);
		else if (msg == 0x201) Native.BeginDrag(target);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
	}
}

// Invisible handle over the chat header: drag moves the window (there is no
// caption any more), a plain click is replayed to Telegram (opens the profile).
internal sealed class HeaderGrip : LayerForm
{
	private IntPtr target;
	private string key = "";
	private bool pending;
	private Point downAt;

	[DllImport("user32")] private static extern IntPtr SetCapture(IntPtr w);
	[DllImport("user32")] private static extern bool ReleaseCapture();
	[DllImport("user32")] private static extern int GetSystemMetrics(int index);

	internal HeaderGrip() : base(false, "Fjord Glass Header Grip")
	{
	}

	internal IntPtr Follow(IntPtr window, Rectangle frame, SectionLayout p, IntPtr below)
	{
		Rectangle area = p == null ? Rectangle.Empty : p.HeaderClick(frame.Width);
		if (area.Width < 20 || area.Height < 10)
		{
			Park();
			return below;
		}
		if (Suspended) return below;
		target = window;
		Point pos = new Point(frame.X + area.X, frame.Y + area.Y);
		string signature = area.Size.ToString();
		if (key != signature || !IsShown)
		{
			using (Bitmap bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppPArgb))
			{
				using (Graphics g = Graphics.FromImage(bmp))
				using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
					g.FillRectangle(catcher, 0, 0, bmp.Width, bmp.Height);
				if (!Upload(bmp, pos))
				{
					Park();
					return below;
				}
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	protected override void Mouse(int msg, Point p)
	{
		if (target == IntPtr.Zero) return;
		switch (msg)
		{
			case 0x201:
			case 0x203:
				pending = true;
				downAt = p;
				SetCapture(Handle);
				break;
			case 0x200:
				if (pending && (Math.Abs(p.X - downAt.X) > Math.Max(4, GetSystemMetrics(68)) || Math.Abs(p.Y - downAt.Y) > Math.Max(4, GetSystemMetrics(69))))
				{
					pending = false;
					Native.BeginDrag(target);
				}
				break;
			case 0x202:
				ReleaseCapture();
				if (pending)
				{
					pending = false;
					Suspend(220);
					Native.ClickHere(false);
				}
				break;
			case 0x205:
				Suspend(220);
				Native.ClickHere(true);
				break;
		}
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		pending = false;
	}
}

// Settings button at the bottom of the folder rail; opens Telegram's main menu.
internal sealed class MenuButton : LayerForm
{
	private readonly GlassSession owner;
	private string key = "";
	private bool inside;
	private bool tracking;
	private bool down;
	private float scale = 1f;
	private Size size;
	private Color icon;

	[DllImport("user32")] private static extern bool TrackMouseEvent(ref MacButtons.TrackInfo info);
	[DllImport("user32")] private static extern IntPtr SetCapture(IntPtr w);
	[DllImport("user32")] private static extern bool ReleaseCapture();

	internal MenuButton(GlassSession session) : base(false, "Fjord Glass Settings")
	{
		owner = session;
	}

	internal static GraphicsPath Gear(float cx, float cy, float s)
	{
		GraphicsPath path = new GraphicsPath(FillMode.Alternate);
		List<PointF> pts = new List<PointF>();
		float ro = 10.2f * s, ri = 7.7f * s;
		for (int k = 0; k < 8; k++)
		{
			double a = k * Math.PI / 4;
			double outer = 0.21, inner = 0.33;
			pts.Add(new PointF(cx + (float)(Math.Cos(a - inner) * ri), cy + (float)(Math.Sin(a - inner) * ri)));
			pts.Add(new PointF(cx + (float)(Math.Cos(a - outer) * ro), cy + (float)(Math.Sin(a - outer) * ro)));
			pts.Add(new PointF(cx + (float)(Math.Cos(a + outer) * ro), cy + (float)(Math.Sin(a + outer) * ro)));
			pts.Add(new PointF(cx + (float)(Math.Cos(a + inner) * ri), cy + (float)(Math.Sin(a + inner) * ri)));
		}
		path.AddPolygon(pts.ToArray());
		float hole = 3.4f * s;
		path.AddEllipse(cx - hole, cy - hole, hole * 2f, hole * 2f);
		return path;
	}

	// Three slider tracks with ring knobs (the "settings / adjust" glyph).
	internal static void Sliders(Graphics g, float cx, float cy, float s, Color c)
	{
		float w = 18f * s, gap = 5.6f * s, r = 2.5f * s, stroke = Math.Max(1.1f, 1.4f * s);
		float x0 = cx - w / 2f, x1 = cx + w / 2f;
		float[] knobs = { 0.68f, 0.30f, 0.68f };
		using (Pen pen = new Pen(c, stroke))
		{
			pen.StartCap = LineCap.Round;
			pen.EndCap = LineCap.Round;
			for (int i = 0; i < 3; i++)
			{
				float y = cy + (i - 1) * gap;
				float kx = x0 + knobs[i] * w;
				if (kx - r - stroke > x0) g.DrawLine(pen, x0, y, kx - r - stroke * 0.5f, y);
				if (kx + r + stroke < x1) g.DrawLine(pen, kx + r + stroke * 0.5f, y, x1, y);
				g.DrawEllipse(pen, kx - r, y - r, 2f * r, 2f * r);
			}
		}
	}

	internal static Bitmap Render(Size size, float s, Color icon, bool hover, bool pressed)
	{
		Bitmap bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
		using (Graphics g = Graphics.FromImage(bmp))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			g.TextRenderingHint = TextRenderingHint.AntiAlias;
			using (SolidBrush catcher = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
				g.FillRectangle(catcher, 0, 0, size.Width, size.Height);
			if (hover || pressed)
			{
				using (GraphicsPath bg = Round(new RectangleF(2f * s, 2f * s, size.Width - 4f * s, size.Height - 4f * s), 10f * s))
				using (SolidBrush b = new SolidBrush(Color.FromArgb(pressed ? 40 : 24, 255, 255, 255)))
					g.FillPath(b, bg);
			}
			Color c = hover ? ControlPaint.Light(icon, 0.4f) : icon;
			Sliders(g, size.Width / 2f, size.Height / 2f, s, c);
		}
		return bmp;
	}

	internal void Follow(Rectangle frame, SectionLayout p, IntPtr below)
	{
		if (p == null || !p.ShowsSettings || p.Modal || !(p.HasStrip || p.Frameless))
		{
			Park();
			return;
		}
		if (Suspended) return;
		scale = p.Scale;
		icon = p.IconColor;
		int inset = (int)(6f * scale);
		size = new Size(Math.Max(10, p.Rail - 2 * inset), (int)(44f * scale));
		Point pos = new Point(frame.X + inset, frame.Bottom - (int)(8f * scale) - size.Height);
		string signature = string.Join("|", new object[] { size, scale, icon.ToArgb(), inside, down });
		if (key != signature || !IsShown || pos != placed)
		{
			using (Bitmap image = Render(size, scale, icon, inside, down))
			{
				if (!Upload(image, pos))
				{
					Park();
					return;
				}
			}
			key = signature;
		}
		Stack(below, pos);
	}

	private void Redraw()
	{
		if (!IsShown) return;
		using (Bitmap image = Render(size, scale, icon, inside, down)) Upload(image, placed);
		key = "";
	}

	protected override void Mouse(int msg, Point p)
	{
		bool over = new Rectangle(Point.Empty, size).Contains(p);
		switch (msg)
		{
			case 0x200:
				if (!tracking)
				{
					MacButtons.TrackInfo t = new MacButtons.TrackInfo { size = Marshal.SizeOf(typeof(MacButtons.TrackInfo)), flags = 2, window = Handle };
					tracking = TrackMouseEvent(ref t);
				}
				if (!inside)
				{
					inside = true;
					Redraw();
				}
				break;
			case 0x2A3:
				tracking = false;
				inside = false;
				Redraw();
				break;
			case 0x201:
			case 0x203:
				down = true;
				SetCapture(Handle);
				Redraw();
				break;
			case 0x202:
				ReleaseCapture();
				bool click = down && over;
				down = false;
				Redraw();
				if (click) owner.OpenMainMenu();
				break;
		}
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		inside = false;
		down = false;
	}
}

// Telegram for macOS keeps Contacts, Calls, Chats and Settings as tabs under the
// chat list. Drawn over the bottom of Telegram's list; clicks run the matching
// Telegram action.
internal sealed class TabBar : LayerForm
{
	internal const int Contacts = 0, Calls = 1, Chats = 2, Settings = 3;

	private readonly GlassSession owner;
	private readonly DesktopFrost frost;
	private IntPtr target;
	private Rectangle frame;
	private Rectangle area;     // frame coordinates
	private SectionLayout layout;
	private string key = "";
	private int hover = -1, pressed = -1;
	private bool tracking;

	[DllImport("user32")] private static extern bool TrackMouseEvent(ref MacButtons.TrackInfo info);
	[DllImport("user32")] private static extern IntPtr SetCapture(IntPtr w);
	[DllImport("user32")] private static extern bool ReleaseCapture();

	internal TabBar(GlassSession session, DesktopFrost wallpaper) : base(false, "Fjord Glass Tabs")
	{
		owner = session;
		frost = wallpaper;
	}

	internal static Rectangle Plan(SectionLayout p, Size frameSize)
	{
		if (p == null || p.StripOnly || !(p.Frameless || p.HasStrip)) return Rectangle.Empty;
		float s = p.Scale;
		if (p.Split - p.Rail < 230f * s || frameSize.Height < 420f * s) return Rectangle.Empty;
		int gut = (int)Math.Round(5f * s);
		int h = (int)Math.Round(46f * s);
		return Rectangle.FromLTRB(p.Rail + gut, frameSize.Height - gut - h, p.Split - gut, frameSize.Height - gut);
	}

	private static void Person(Graphics g, float cx, float cy, float s, Color c, Color cut)
	{
		float r = 10f * s;
		using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, cx - r, cy - r, 2f * r, 2f * r);
		using (GraphicsPath inner = new GraphicsPath())
		using (SolidBrush b = new SolidBrush(cut))
		{
			inner.AddEllipse(cx - r + 1.2f * s, cy - r + 1.2f * s, 2f * r - 2.4f * s, 2f * r - 2.4f * s);
			g.SetClip(inner);
			float hr = 3.7f * s;
			g.FillEllipse(b, cx - hr, cy - 6.6f * s, 2f * hr, 2f * hr);
			g.FillEllipse(b, cx - 7.4f * s, cy + 2.4f * s, 14.8f * s, 12f * s);
			g.ResetClip();
		}
	}

	private static void Phone(Graphics g, float cx, float cy, float s, Color c)
	{
		// A handset: a thick curved spine with an earpiece and a mouthpiece.
		using (GraphicsPath path = new GraphicsPath())
		{
			float R = 10.5f * s;
			float ox = cx + 5.2f * s, oy = cy - 5.2f * s;
			path.AddArc(ox - R, oy - R, 2f * R, 2f * R, 100f, 70f);
			using (Pen pen = new Pen(c, 4.4f * s))
			{
				pen.StartCap = LineCap.Round;
				pen.EndCap = LineCap.Round;
				g.DrawPath(pen, path);
			}
		}
		using (SolidBrush b = new SolidBrush(c))
		{
			foreach (float a in new[] { 100f, 170f })
			{
				double t = a * Math.PI / 180.0;
				float px = cx + 5.2f * s + (float)Math.Cos(t) * 10.5f * s;
				float py = cy - 5.2f * s + (float)Math.Sin(t) * 10.5f * s;
				GraphicsState st = g.Save();
				g.TranslateTransform(px, py);
				g.RotateTransform(a + 90f);
				using (GraphicsPath pad = RoundRect(new RectangleF(-4.1f * s, -2.8f * s, 8.2f * s, 5.6f * s), 2.2f * s))
					g.FillPath(b, pad);
				g.Restore(st);
			}
		}
	}

	private static GraphicsPath RoundRect(RectangleF r, float radius)
	{
		return Round(r, radius);
	}

	private static void Bubbles(Graphics g, float cx, float cy, float s, Color c, Color cut, bool filled)
	{
		RectangleF back = new RectangleF(cx - 10.5f * s, cy - 8.5f * s, 14.5f * s, 11f * s);
		RectangleF front = new RectangleF(cx - 4f * s, cy - 3.2f * s, 14.5f * s, 11f * s);
		using (GraphicsPath bp = Bubble(back, s, false))
		using (GraphicsPath fp = Bubble(front, s, true))
		using (SolidBrush b = new SolidBrush(c))
		using (Pen gap = new Pen(cut, 2.2f * s))
		using (Pen line = new Pen(c, 1.7f * s))
		{
			if (filled)
			{
				g.FillPath(b, bp);
				g.DrawPath(gap, fp);
				g.FillPath(b, fp);
			}
			else
			{
				g.DrawPath(line, bp);
				using (SolidBrush cb = new SolidBrush(cut)) g.FillPath(cb, fp);
				g.DrawPath(line, fp);
			}
		}
	}

	private static GraphicsPath Bubble(RectangleF r, float s, bool tailRight)
	{
		GraphicsPath p = Round(r, 5f * s);
		float tx = tailRight ? r.Right - 3.5f * s : r.Left + 3.5f * s;
		float dir = tailRight ? 1f : -1f;
		p.AddPolygon(new[] { new PointF(tx - dir * 3f * s, r.Bottom - 2f * s), new PointF(tx + dir * 2.6f * s, r.Bottom + 3f * s), new PointF(tx + dir * 0.6f * s, r.Bottom - 2f * s) });
		p.FillMode = FillMode.Winding;
		return p;
	}

	internal static Bitmap Render(Size size, float s, Color bgTint, Color icon, Color accent, int hover, int pressed, float dim, Func<int, int, int> glassAt)
	{
		Bitmap bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
		int tg = SectionEdges.Dimmed(bgTint, dim).ToArgb() & 0xFFFFFF;
		BitmapData data = bmp.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
		try
		{
			int[] row = new int[size.Width];
			for (int y = 0; y < size.Height; y++)
			{
				for (int x = 0; x < size.Width; x++)
				{
					int glass = glassAt == null ? (DesktopFrost.Base.ToArgb() & 0xFFFFFF) : glassAt(x, y);
					row[x] = unchecked((int)0xFF000000) | GlassSampler.Over(tg, glass);
				}
				Marshal.Copy(row, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), size.Width);
			}
		}
		finally
		{
			bmp.UnlockBits(data);
		}
		Color cut = Color.FromArgb(bmp.GetPixel(size.Width / 2, size.Height / 2).ToArgb() | unchecked((int)0xFF000000));
		using (Graphics g = Graphics.FromImage(bmp))
		{
			g.SmoothingMode = SmoothingMode.AntiAlias;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			using (Pen sep = new Pen(Color.FromArgb((int)(34 * dim), 255, 255, 255), Math.Max(1f, s)))
				g.DrawLine(sep, 0, 0.5f, size.Width, 0.5f);
			float slot = size.Width / 4f;
			for (int i = 0; i < 4; i++)
			{
				float cx = slot * (i + 0.5f), cy = size.Height / 2f + 0.5f * s;
				if (i == hover || i == pressed)
				{
					using (GraphicsPath bg = Round(new RectangleF(cx - 22f * s, cy - 17f * s, 44f * s, 34f * s), 10f * s))
					using (SolidBrush b = new SolidBrush(Color.FromArgb(i == pressed ? 40 : 22, 255, 255, 255)))
						g.FillPath(b, bg);
				}
				Color c = i == Chats ? accent : (i == hover ? ControlPaint.Light(icon, 0.4f) : icon);
				c = SectionEdges.Dimmed(c, dim);
				switch (i)
				{
					case Contacts: Person(g, cx, cy, s, c, cut); break;
					case Calls: Phone(g, cx, cy, s, c); break;
					case Chats: Bubbles(g, cx, cy, s, c, cut, true); break;
					default:
						using (GraphicsPath gear = MenuButton.Gear(cx, cy, s * 0.92f))
						using (SolidBrush b = new SolidBrush(c))
							g.FillPath(b, gear);
						break;
				}
			}
		}
		return bmp;
	}

	internal IntPtr Follow(IntPtr window, Rectangle bounds, SectionLayout p, IntPtr below)
	{
		if (p != null) p.TabTop = 0;
		Rectangle a = Plan(p, bounds.Size);
		if (a.IsEmpty)
		{
			Park();
			return below;
		}
		target = window;
		frame = bounds;
		area = a;
		layout = p;
		p.TabTop = a.Top;
		Point pos = new Point(bounds.X + a.X, bounds.Y + a.Y);
		string signature = string.Join("|", new object[] { a, p.ListColor.ToArgb(), p.IconColor.ToArgb(), p.Accent.ToArgb(), p.Dim.ToString("0.00"), hover, pressed, Native.GlassAlpha, pos });
		if (key != signature || !IsShown)
		{
			if (!Draw(pos))
			{
				Park();
				p.TabTop = 0;
				return below;
			}
			key = signature;
		}
		return Stack(below, pos);
	}

	private bool Draw(Point pos)
	{
		if (layout == null) return false;
		GlassSampler glass = new GlassSampler(frost, new Rectangle(pos, area.Size));
		using (Bitmap image = Render(area.Size, layout.Scale, layout.ListColor, layout.IconColor, layout.Accent, hover, pressed, layout.Dim, (x, y) => glass.At(pos.X + x, pos.Y + y)))
			return Upload(image, pos);
	}

	private int Index(Point p)
	{
		if (area.Width <= 0 || p.X < 0 || p.Y < 0 || p.X >= area.Width || p.Y >= area.Height) return -1;
		return Math.Min(3, p.X * 4 / area.Width);
	}

	private void Redraw()
	{
		if (!IsShown) return;
		Draw(placed);
		key = "";
	}

	protected override void Mouse(int msg, Point p)
	{
		int i = Index(p);
		switch (msg)
		{
			case 0x200:
				if (!tracking)
				{
					MacButtons.TrackInfo t = new MacButtons.TrackInfo { size = Marshal.SizeOf(typeof(MacButtons.TrackInfo)), flags = 2, window = Handle };
					tracking = TrackMouseEvent(ref t);
				}
				if (i != hover)
				{
					hover = i;
					Redraw();
				}
				break;
			case 0x2A3:
				tracking = false;
				hover = -1;
				Redraw();
				break;
			case 0x201:
			case 0x203:
				pressed = i;
				SetCapture(Handle);
				Redraw();
				break;
			case 0x202:
				ReleaseCapture();
				int was = pressed;
				pressed = -1;
				Redraw();
				if (was >= 0 && was == i) owner.Tab(was);
				break;
		}
	}

	protected override void WndProc(ref Message m)
	{
		if (m.Msg == 0x20A && target != IntPtr.Zero)
		{
			// Scroll the chat list underneath.
			Native.PostMessage(target, 0x20A, m.WParam, m.LParam);
			m.Result = IntPtr.Zero;
			return;
		}
		base.WndProc(ref m);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		hover = pressed = -1;
	}
}

// Telegram for macOS has no menu button above the folders: they start right
// under the traffic lights. This shows Telegram's own folder rail moved up by
// the (hidden) menu button's height, kept live, and replays clicks at the
// matching spot of the real rail underneath.
internal sealed class RailLift : LayerForm
{
	private readonly DesktopFrost frost;
	private IntPtr target;
	private Rectangle frame;     // Telegram's visible frame (screen)
	private Point border;        // frame origin inside the window rectangle
	private Rectangle area;      // our window, frame coordinates
	private int start;           // first lifted row (frame y)
	private int shift;           // how far the folders move up
	private int sourceEnd;       // Telegram rows from here down belong to the Settings corner
	private int railFill;
	private float dim = 1f;
	private int[] shot;
	private Bitmap grab;
	private string key = "";
	private bool down;
	private bool rightDown;
	private Point downAt;
	private bool passing;
	private int passUntil;
	private int checkAt;
	private int[] before;
	private Point retryAt;

	[DllImport("user32")] private static extern IntPtr SetCapture(IntPtr w);
	[DllImport("user32")] private static extern bool ReleaseCapture();
	[DllImport("user32")] private static extern IntPtr GetWindowDC(IntPtr w);
	[DllImport("user32")] private static extern int ReleaseDC(IntPtr w, IntPtr dc);
	[DllImport("gdi32")] private static extern bool BitBlt(IntPtr dst, int x, int y, int width, int height, IntPtr src, int sx, int sy, uint rop);
	[DllImport("user32")] private static extern int GetSystemMetrics(int index);

	internal RailLift(DesktopFrost wallpaper) : base(false, "Fjord Glass Folder Rail")
	{
		frost = wallpaper;
	}

	// Where the lifted rail goes, or false when it can't be lifted right now.
	internal static bool Plan(SectionLayout p, Size frameSize, out Rectangle area, out int start, out int shift, out int sourceEnd)
	{
		area = Rectangle.Empty;
		start = shift = sourceEnd = 0;
		if (p == null || p.StripOnly || !p.Frameless || p.HasStrip || !p.ShowsSettings) return false;
		float s = p.Scale;
		// Telegram's main-menu button at the top of the rail is 54px tall.
		int first = p.Top + (int)Math.Round(54f * s);
		if (p.Menu.Bottom >= first - 2) return false;
		if (p.RailNext > 0 && p.RailNext < first - 1) return false;
		start = (int)Math.Round(26f * s);
		shift = first - start;
		if (shift < (int)(10f * s)) return false;
		int gut = (int)Math.Round(5f * s);
		area = Rectangle.FromLTRB(gut, p.Top + 1, p.Rail - gut, frameSize.Height - gut);
		sourceEnd = frameSize.Height - (int)Math.Round(66f * s);
		return area.Width >= 20 && sourceEnd - shift > start + (int)(120f * s);
	}

	private int[] Grab()
	{
		if (target == IntPtr.Zero) return null;
		int w = area.Width;
		int rows = Math.Min(area.Bottom, sourceEnd - shift) - start;
		if (w <= 0 || rows <= 0) return null;
		IntPtr dc = GetWindowDC(target);
		if (dc == IntPtr.Zero) return null;
		try
		{
			if (grab == null || grab.Width != w || grab.Height != rows)
			{
				if (grab != null) grab.Dispose();
				grab = new Bitmap(w, rows, PixelFormat.Format32bppRgb);
			}
			bool ok;
			using (Graphics g = Graphics.FromImage(grab))
			{
				IntPtr hdc = g.GetHdc();
				try { ok = BitBlt(hdc, 0, 0, w, rows, dc, border.X + area.Left, border.Y + start + shift, 0x00CC0020u); }
				finally { g.ReleaseHdc(hdc); }
			}
			if (!ok) return null;
			BitmapData data = grab.LockBits(new Rectangle(0, 0, w, rows), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
			try
			{
				int[] px = new int[w * rows];
				for (int y = 0; y < rows; y++)
					Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), px, y * w, w);
				return px;
			}
			finally
			{
				grab.UnlockBits(data);
			}
		}
		finally
		{
			ReleaseDC(target, dc);
		}
	}

	private static bool Same(int[] a, int[] b)
	{
		if (a == null || b == null || a.Length != b.Length) return false;
		for (int i = 0; i < a.Length; i++)
		{
			if (a[i] != b[i]) return false;
		}
		return true;
	}

	// Telegram's pixels as they look on screen: 'GlassAlpha' over the blurred wallpaper.
	private bool Draw(Point pos)
	{
		int w = area.Width, h = area.Height;
		int rows = shot == null ? 0 : shot.Length / Math.Max(1, w);
		int empty = SectionEdges.Dimmed(Color.FromArgb(railFill), dim).ToArgb() & 0xFFFFFF;
		// Rows with nothing to lift take the colour of Telegram's empty rail bottom
		// (captured live, so it dims together with Telegram).
		int last = (rows - 1) * w;
		GlassSampler glass = new GlassSampler(frost, new Rectangle(pos.X, pos.Y, w, h));
		using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
		{
			BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
			try
			{
				int[] line = new int[w];
				for (int y = 0; y < h; y++)
				{
					int src = area.Top + y - start;
					bool real = src >= 0 && src < rows;
					for (int x = 0; x < w; x++)
					{
						int tg = real ? (shot[src * w + x] & 0xFFFFFF) : rows > 0 ? (shot[last + x] & 0xFFFFFF) : empty;
						line[x] = unchecked((int)0xFF000000) | GlassSampler.Over(tg, glass.At(pos.X + x, pos.Y + y));
					}
					Marshal.Copy(line, 0, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), w);
				}
			}
			finally
			{
				bmp.UnlockBits(data);
			}
			return Upload(bmp, pos);
		}
	}

	internal IntPtr Follow(IntPtr window, Rectangle bounds, SectionLayout p, IntPtr below)
	{
		if (p != null) p.Lifted = false;
		Rectangle a;
		int st, sh, end;
		if (!Plan(p, bounds.Size, out a, out st, out sh, out end))
		{
			Park();
			return below;
		}
		if (Suspended) return below;
		Native.Rect wr;
		if (!Native.GetWindowRect(window, out wr))
		{
			Park();
			return below;
		}
		bool sameGeometry = target == window && a == area && st == start && sh == shift && end == sourceEnd;
		target = window;
		area = a;
		start = st;
		shift = sh;
		sourceEnd = end;
		frame = bounds;
		border = new Point(bounds.Left - wr.Left, bounds.Top - wr.Top);
		railFill = p.RailFill.ToArgb();
		dim = p.Dim;
		int[] fresh = Grab();
		if (fresh == null && !(sameGeometry && shot != null))
		{
			Park();
			return below;
		}
		Point pos = new Point(bounds.X + area.X, bounds.Y + area.Y);
		string signature = string.Join("|", new object[] { area, start, shift, sourceEnd, railFill, p.Dim.ToString("0.00"), Native.GlassAlpha, pos });
		if (key != signature || !IsShown || (fresh != null && !Same(fresh, shot)))
		{
			if (fresh != null) shot = fresh;
			if (!Draw(pos))
			{
				Park();
				return below;
			}
			key = signature;
		}
		p.Lifted = true;
		p.LiftTop = start;
		return Stack(below, pos);
	}

	// Called often: keeps the copy in step with Telegram (badges, selection, hover).
	internal void Tick()
	{
		if (passing && Environment.TickCount - passUntil >= 0) Pass(false);
		if (!IsShown || target == IntPtr.Zero || !Native.IsWindow(target)) return;
		int[] fresh = Grab();
		if (fresh != null && !Same(fresh, shot))
		{
			shot = fresh;
			Draw(placed);
		}
		if (checkAt != 0 && Environment.TickCount - checkAt >= 0)
		{
			checkAt = 0;
			// Telegram ignored the posted click (nothing changed): send a real one.
			if (Same(shot, before)) Inject(retryAt, false);
			before = null;
		}
	}

	private void Pass(bool on)
	{
		int ex = Native.GetLong(Handle, -20);
		Native.SetLong(Handle, -20, on ? (ex | 0x20) : (ex & ~0x20));
		passing = on;
	}

	// A real click at the matching spot of Telegram's rail, with this window
	// briefly click-through so the click lands on Telegram.
	private void Inject(Point screen, bool right)
	{
		Pass(true);
		passUntil = Environment.TickCount + 90;
		Native.InjectClick(screen, right);
	}

	private bool Source(Point p, out Point screen)
	{
		screen = Point.Empty;
		int fy = area.Top + p.Y;
		if (p.X < 0 || p.X >= area.Width || fy < start || fy + shift >= sourceEnd) return false;
		screen = new Point(frame.X + area.Left + p.X, frame.Y + fy + shift);
		return true;
	}

	protected override void Mouse(int msg, Point p)
	{
		if (target == IntPtr.Zero) return;
		Point screen;
		switch (msg)
		{
			case 0x201:
			case 0x203:
				down = true;
				downAt = p;
				SetCapture(Handle);
				break;
			case 0x202:
				ReleaseCapture();
				if (!down) break;
				down = false;
				if (Math.Abs(p.X - downAt.X) > Math.Max(4, GetSystemMetrics(68)) || Math.Abs(p.Y - downAt.Y) > Math.Max(4, GetSystemMetrics(69))) break;
				if (!Source(p, out screen)) break;
				Native.SetForegroundWindow(target);
				before = shot;
				retryAt = screen;
				checkAt = Environment.TickCount + 180;
				Native.PostClick(target, screen);
				break;
			case 0x204:
				rightDown = true;
				break;
			case 0x205:
				if (!rightDown) break;
				rightDown = false;
				if (Source(p, out screen)) Inject(screen, true);
				break;
		}
	}

	protected override void WndProc(ref Message m)
	{
		if (m.Msg == 0x20A && target != IntPtr.Zero)
		{
			long lp = m.LParam.ToInt64();
			Point at = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
			Native.PostMessage(target, 0x20A, m.WParam, Native.Point32(new Point(at.X, at.Y + shift)));
			m.Result = IntPtr.Zero;
			return;
		}
		base.WndProc(ref m);
	}

	internal void Park()
	{
		HideLayer();
		key = "";
		down = rightDown = false;
		checkAt = 0;
		if (passing && IsHandleCreated) Pass(false);
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing && grab != null)
		{
			grab.Dispose();
			grab = null;
		}
		base.Dispose(disposing);
	}
}

// Applying the bundled theme without hunting for the file: the setup leaves a
// note, and for a while the helper fills Telegram's "Choose from file" dialog
// (the one whose file types list Telegram themes) with the theme's path.
internal static class ThemeAssist
{
	private delegate bool EnumProc(IntPtr w, IntPtr l);
	[DllImport("user32")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
	[DllImport("user32")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
	[DllImport("user32")] private static extern int GetDlgCtrlID(IntPtr w);
	[DllImport("user32")] private static extern IntPtr GetParent(IntPtr w);
	[DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendText(IntPtr w, uint msg, IntPtr wp, StringBuilder lp, uint flags, uint timeout, out IntPtr result);
	[DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendText(IntPtr w, uint msg, IntPtr wp, string lp, uint flags, uint timeout, out IntPtr result);

	private const int Minutes = 30;
	private static readonly HashSet<IntPtr> handled = new HashSet<IntPtr>();

	internal static string NotePath
	{
		get { return Path.Combine(GlassSession.StateDir, "theme-assist.txt"); }
	}

	internal static string ThemePath
	{
		get { return Path.Combine(GlassSession.StateDir, "Fjord Slate.tdesktop-theme"); }
	}

	internal static void Begin()
	{
		try { File.WriteAllText(NotePath, DateTime.UtcNow.Ticks.ToString()); } catch (Exception) { }
	}

	internal static void Finish()
	{
		try { if (File.Exists(NotePath)) File.Delete(NotePath); } catch (Exception) { }
	}

	// Until when (helper clock) to keep watching, 0 when not asked to.
	internal static long Window(long now)
	{
		try
		{
			if (!File.Exists(NotePath) || !File.Exists(ThemePath)) return 0;
			long ticks;
			if (!long.TryParse(File.ReadAllText(NotePath).Trim(), out ticks)) return 0;
			TimeSpan left = new DateTime(ticks, DateTimeKind.Utc).AddMinutes(Minutes) - DateTime.UtcNow;
			if (left <= TimeSpan.Zero || left > TimeSpan.FromMinutes(Minutes + 1)) return 0;
			return now + (long)left.TotalMilliseconds;
		}
		catch (Exception)
		{
			return 0;
		}
	}

	private static string ClassOf(IntPtr w)
	{
		StringBuilder sb = new StringBuilder(64);
		Native.GetClassName(w, sb, sb.Capacity);
		return sb.ToString();
	}

	private static string TextOf(IntPtr w)
	{
		StringBuilder sb = new StringBuilder(1024);
		IntPtr result;
		if (SendText(w, 0x000D, new IntPtr(sb.Capacity), sb, 0x0002, 200, out result) == IntPtr.Zero) return "";
		return sb.ToString();
	}

	private static bool Under(IntPtr w, IntPtr top, int id)
	{
		for (IntPtr c = w; c != IntPtr.Zero && c != top; c = GetParent(c))
		{
			if (GetDlgCtrlID(c) == id) return true;
		}
		return false;
	}

	internal static bool Poll(int pid)
	{
		List<IntPtr> dialogs = new List<IntPtr>();
		EnumWindows((w, l) =>
		{
			uint owner;
			Native.GetWindowThreadProcessId(w, out owner);
			if (owner == pid && Native.IsWindowVisible(w) && ClassOf(w) == "#32770") dialogs.Add(w);
			return true;
		}, IntPtr.Zero);
		foreach (IntPtr d in dialogs)
		{
			if (handled.Contains(d)) continue;
			IntPtr types = IntPtr.Zero, name = IntPtr.Zero, open = IntPtr.Zero;
			EnumChildWindows(d, (c, l) =>
			{
				string cls = ClassOf(c);
				int id = GetDlgCtrlID(c);
				if (cls == "ComboBox" && id == 0x470) types = c;
				else if (cls == "Edit" && name == IntPtr.Zero && Under(c, d, 0x47C)) name = c;
				else if (cls == "Button" && id == 1) open = c;
				return true;
			}, IntPtr.Zero);
			if (types == IntPtr.Zero || name == IntPtr.Zero) continue;
			if (TextOf(types).IndexOf("tdesktop-theme", StringComparison.OrdinalIgnoreCase) < 0) continue;
			handled.Add(d);
			IntPtr result;
			SendText(name, 0x000C, IntPtr.Zero, ThemePath, 0x0002, 500, out result);
			Native.PostMessage(d, 0x0111, new IntPtr(1), open);
			return true;
		}
		return false;
	}
}

// Writes snapshot.png / layout.txt into the state folder when
// snapshot.request appears there (used to check the result remotely).
internal static class Diagnostics
{
	private static long nextCheck;
	private static long autoAt = 0;

	internal static void Clean()
	{
		foreach (string name in new[] { "snapshot.png", "layout.txt", "telegram.png" })
		{
			try { File.Delete(Path.Combine(GlassSession.StateDir, name)); } catch (Exception) { }
		}
	}

	internal static void MaybeSnapshot(IntPtr window, int pid, SectionEdges edges, long now)
	{
		if (now < nextCheck) return;
		nextCheck = now + 500;
		string request = Path.Combine(GlassSession.StateDir, "snapshot.request");
		bool auto = autoAt > 0 && now >= autoAt && window != IntPtr.Zero;
		if (!auto && !File.Exists(request)) return;
		if (auto) autoAt = 0;
		bool picture = true;
		try { picture = !File.ReadAllText(request).Contains("nopng"); } catch (Exception) { }
		try { File.Delete(request); } catch (Exception) { }
		List<string> lines = new List<string>();
		try
		{
			lines.Add("time " + DateTime.Now.ToString("s") + ", version " + GlassSession.Version + ", frameless " + Native.CaptionStripped(window));
			if (window == IntPtr.Zero)
			{
				lines.Add("no telegram window");
				return;
			}
			Rectangle frame = Native.Frame(window);
			Native.Rect wr;
			Native.GetWindowRect(window, out wr);
			Point client = Point.Empty;
			Native.ClientToScreen(window, ref client);
			lines.Add("frame " + frame + ", window " + wr.ToRectangle() + ", client origin " + client + ", dpi " + Native.GetDpiForWindow(window) + ", zoomed " + Native.IsZoomed(window));
			lines.Add("style " + Native.GetLong(window, -16).ToString("X8") + ", exstyle " + Native.GetLong(window, -20).ToString("X8") + ", region " + Native.HasRegion(window) + " (" + Native.LastRegion + ")");
			StringBuilder title = new StringBuilder(256);
			Native.GetWindowText(window, title, title.Capacity);
			lines.Add("title " + title);
			lines.Add("layout " + edges.LayoutInfo);
			SectionLayout l = edges.Current;
			if (l != null) lines.Add("current " + l.Signature + " settings " + l.ShowsSettings + " strip " + l.HasStrip);
			int capY = client.Y - frame.Top;
			foreach (int y in new[] { Math.Max(2, capY / 2), 3 })
			{
				StringBuilder hits = new StringBuilder("nchittest y=" + y + ":");
				int lastHit = int.MinValue, runStart = 0;
				for (int x = 0; x <= frame.Width + 2; x += 3)
				{
					int hit = x >= frame.Width ? int.MaxValue : Native.HitTest(window, new Point(frame.Left + x, frame.Top + y));
					if (hit != lastHit)
					{
						if (lastHit != int.MinValue) hits.Append(" [" + runStart + "-" + (x - 1) + "]=" + lastHit);
						lastHit = hit;
						runStart = x;
					}
				}
				lines.Add(hits.ToString());
			}
			IntPtr w = Native.GetWindow(window, 3u);
			for (int i = 0; i < 8 && w != IntPtr.Zero; i++)
			{
				uint opid;
				Native.GetWindowThreadProcessId(w, out opid);
				string pname = "?";
				try { using (Process p = Process.GetProcessById((int)opid)) pname = p.ProcessName; } catch (Exception) { }
				Native.Rect r;
				Native.GetWindowRect(w, out r);
				StringBuilder cls = new StringBuilder(128);
				Native.GetClassName(w, cls, cls.Capacity);
				StringBuilder txt = new StringBuilder(128);
				Native.GetWindowText(w, txt, txt.Capacity);
				if (Native.IsWindowVisible(w) && r.ToRectangle().IntersectsWith(frame))
					lines.Add("above[" + i + "] " + pname + " class=" + cls + " text=" + txt + " rect=" + r.ToRectangle() + " ex=" + Native.GetLong(w, -20).ToString("X8"));
				w = Native.GetWindow(w, 3u);
			}
			if (!picture) return;
			Rectangle shot = Rectangle.Intersect(Rectangle.Inflate(frame, 24, 24), SystemInformation.VirtualScreen);
			using (Bitmap bmp = Native.CaptureScreen(shot))
				bmp.Save(Path.Combine(GlassSession.StateDir, "snapshot.png"), ImageFormat.Png);
			using (Bitmap raw = Native.CaptureWindow(window))
			{
				if (raw != null)
				{
					raw.Save(Path.Combine(GlassSession.StateDir, "telegram.png"), ImageFormat.Png);
					lines.Add("telegram.png = Telegram's window surface, origin " + wr.ToRectangle().Location + " (frame at +" + (frame.Left - wr.Left) + ",+" + (frame.Top - wr.Top) + ")");
				}
			}
			lines.Add("snapshot origin " + shot.Location + " (frame at +" + (frame.Left - shot.Left) + ",+" + (frame.Top - shot.Top) + ")");
		}
		catch (Exception ex)
		{
			lines.Add("error " + ex);
		}
		finally
		{
			try { File.WriteAllLines(Path.Combine(GlassSession.StateDir, "layout.txt"), lines); } catch (Exception) { }
		}
	}
}
