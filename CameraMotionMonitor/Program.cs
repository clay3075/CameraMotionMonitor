using System.Text.Json;
using Microsoft.Win32;
using OpenCvSharp;
using Size = System.Drawing.Size;

class Program
{
    private static NotifyIcon? MyNotifyIcon { get; set; }
    private static bool isPaused = false;
    private static bool cameraOk = true;  // False while the camera can't be opened / has disconnected (shown in the tray)

    // Global position variables
    public static int globalX = 100; // Default starting position
    public static int globalY = 100;
    public static int globalWidth = 320;
    public static int globalHeight = 240;
    public static int cooldownSeconds = 5;  // Minimum time between motion alerts (adjustable from the tray menu)
    public static bool clickThrough = false;  // When true the always-on view ignores mouse clicks
    private static int cameraIndex = 1;       // Which camera to use (tray menu)
    private static int sensitivityLevel = 2;  // 0 = very low ... 4 = very high, 2 = normal (tray menu)
    private static int flashMode = 0;         // 0 = all screens, 1 = the screen the camera view is on, 2 = primary screen
    private static bool moveMode = false;     // Not saved: when true the view is a normal window you can move/resize
    private static ToolStripMenuItem? moveModeItem;
    private static bool ShowLiveView => alwaysShowCamera || moveMode;

    // How long the camera may deliver no frames before it is closed and reopened
    private const int StallTimeoutMs = 5000;

    // Multiplier on the motion threshold for each sensitivity level (higher = needs more motion)
    private static readonly double[] SensitivityMultipliers = [4, 2, 1, 0.5, 0.25];

    // Settings are stored next to the exe (not the working directory, which is System32 when started by Windows at login)
    private static readonly string SettingsFile = Path.Combine(AppContext.BaseDirectory, "position.json");
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "CameraMotionMonitor";

    // When true the camera is always shown and motion only flashes the screen
    public static bool alwaysShowCamera = false;
    private static Control? uiInvoker;      // Lives on the UI thread, used to marshal calls from the capture thread
    private static LiveForm? liveForm;
    private static PictureBox? livePictureBox;
    private static Label? liveLabel;                 // Status text shown over the live view
    private static string? liveMessage = "Starting camera...";
    private static int liveUpdatePending;            // 1 while a frame is waiting on the UI thread
    private static List<(string device, Form[] forms)> borderScreens = [];  // Pre-built flash borders, one set per screen
    private static System.Windows.Forms.Timer? flashTimer;

    [STAThread]
    static void Main()
    {
        // Create a mutex to ensure only one instance of the application is running
        using Mutex mutex = new(true, "{BB9C8B47-DB02-4039-8D9E-7111471BA67C}", out bool isNewInstance);
        if (!isNewInstance)
        {
            // If the mutex is already acquired by another instance, notify the user and exit
            MessageBox.Show("CameraMotionMonitor: The application is already running - check your notification area / system tray!", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return; // Exit the application
        }

        // Load position from the configuration file when the app starts
        LoadPosition();

        // Initialize the application in STAThread mode (required for UI elements like NotifyIcon)
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // notification area icon (tray)
        MyNotifyIcon = new NotifyIcon
        {
            Visible = true,
            Text = "Camera Motion Monitor",
            Icon = SystemIcons.Information  // Default system icon
        };

        // Create context menu for the system tray
        ContextMenuStrip contextMenu = new();
        ToolStripMenuItem pauseItem = new("Pause Monitoring");
        ToolStripMenuItem alwaysShowItem = new("Always Show Camera")
        {
            CheckOnClick = true,
            Checked = alwaysShowCamera
        };
        ToolStripMenuItem clickThroughItem = new("Ignore Mouse Clicks")
        {
            CheckOnClick = true,
            Checked = clickThrough
        };
        moveModeItem = new("Move Mode") { CheckOnClick = true };

        ToolStripMenuItem cameraItem = BuildChoiceMenu("Camera",
            [("Camera 0", 0), ("Camera 1", 1), ("Camera 2", 2), ("Camera 3", 3), ("Camera 4", 4)],
            cameraIndex, value => cameraIndex = value);  // The capture loop notices and switches cameras
        ToolStripMenuItem sensitivityItem = BuildChoiceMenu("Sensitivity",
            [("Very Low", 0), ("Low", 1), ("Normal", 2), ("High", 3), ("Very High", 4)],
            sensitivityLevel, value => sensitivityLevel = value);
        ToolStripMenuItem cooldownItem = BuildChoiceMenu("Cooldown",
            [("1 second", 1), ("2 seconds", 2), ("3 seconds", 3), ("5 seconds", 5), ("10 seconds", 10),
             ("15 seconds", 15), ("30 seconds", 30), ("60 seconds", 60)],
            cooldownSeconds, value => cooldownSeconds = value);
        ToolStripMenuItem flashItem = BuildChoiceMenu("Flash Screens",
            [("All Screens", 0), ("Camera View's Screen", 1), ("Primary Screen", 2)],
            flashMode, value => flashMode = value);

        ToolStripMenuItem startWithWindowsItem = new("Start With Windows")
        {
            CheckOnClick = true,
            Checked = IsStartWithWindows()
        };
        ToolStripMenuItem exitItem = new("Exit");

        // Hook up events for menu items
        void TogglePause()
        {
            isPaused = !isPaused;  // The capture loop releases / reopens the camera
            pauseItem.Text = isPaused ? "Resume Monitoring" : "Pause Monitoring";
            UpdateTray();
        }

        pauseItem.Click += (sender, e) => TogglePause();
        MyNotifyIcon.DoubleClick += (sender, e) => TogglePause();

        alwaysShowItem.Click += (sender, e) =>
        {
            alwaysShowCamera = alwaysShowItem.Checked;
            ApplyAlwaysShow();
            SavePosition();  // Remember the setting
        };

        clickThroughItem.Click += (sender, e) =>
        {
            clickThrough = clickThroughItem.Checked;
            if (liveForm != null) liveForm.ClickThrough = clickThrough && !moveMode;
            SavePosition();  // Remember the setting
        };

        moveModeItem.Click += (sender, e) =>
        {
            // On: the camera view becomes a normal window to move/resize/snap. Off: its position and size are saved.
            moveMode = moveModeItem.Checked;
            ApplyMoveMode();
        };

        startWithWindowsItem.Click += (sender, e) =>
        {
            try
            {
                SetStartWithWindows(startWithWindowsItem.Checked);
            }
            catch (Exception ex)
            {
                startWithWindowsItem.Checked = IsStartWithWindows();  // Show the real state
                MessageBox.Show($"Couldn't change the startup setting: {ex.Message}", "Camera Motion Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        exitItem.Click += (sender, e) =>
        {
            // Exit application
            Application.Exit();
        };

        // Add items to context menu
        contextMenu.Items.AddRange([
            pauseItem, alwaysShowItem, moveModeItem, clickThroughItem,
            new ToolStripSeparator(),
            cameraItem, sensitivityItem, cooldownItem, flashItem,
            new ToolStripSeparator(),
            startWithWindowsItem, exitItem]);

        // Assign context menu to the NotifyIcon
        MyNotifyIcon.ContextMenuStrip = contextMenu;

        // Control created on the UI thread so the capture thread can marshal UI work to it
        uiInvoker = new Control();
        _ = uiInvoker.Handle;
        InitBorderForms();
        ApplyAlwaysShow();
        UpdateTray();

        // Start video capture in a separate task
        Task.Run(() => StartVideoCapture());

        // Run the application to keep the tray icon active
        Application.Run();
    }

    // A submenu of mutually exclusive choices; the current one is ticked and a pick is saved immediately
    static ToolStripMenuItem BuildChoiceMenu(string title, (string label, int value)[] options, int current, Action<int> onChosen)
    {
        ToolStripMenuItem menu = new(title);
        foreach (var (label, value) in options)
        {
            ToolStripMenuItem item = new(label) { Checked = value == current };
            item.Click += (sender, e) =>
            {
                foreach (ToolStripMenuItem other in menu.DropDownItems)
                    other.Checked = other == item;
                onChosen(value);
                SavePosition();  // Remember the setting
            };
            menu.DropDownItems.Add(item);
        }
        return menu;
    }

    static bool IsStartWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) != null;
    }

    static void SetStartWithWindows(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enable)
            key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
        else
            key.DeleteValue(RunValueName, false);
    }

    // Tray icon and tooltip reflect the state: monitoring, paused, or camera trouble. Safe from any thread.
    static void UpdateTray()
    {
        if (uiInvoker == null) return;
        if (uiInvoker.InvokeRequired)
        {
            try
            {
                uiInvoker.BeginInvoke(() => UpdateTray());
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // UI is shutting down
            }
            return;
        }

        if (MyNotifyIcon == null) return;
        var (text, icon) = isPaused ? ("Paused", SystemIcons.Warning)
            : cameraOk ? ("Monitoring", SystemIcons.Information)
            : ("Camera not found, retrying", SystemIcons.Error);
        MyNotifyIcon.Text = "Camera Motion Monitor - " + text;
        MyNotifyIcon.Icon = icon;
    }

    static void SetCameraState(bool ok)
    {
        if (cameraOk == ok) return;
        cameraOk = ok;
        UpdateTray();
    }

    // DirectShow opens far faster than the default Media Foundation backend; fall back to default if it fails
    static VideoCapture OpenCamera(int index)
    {
        var capture = new VideoCapture(index, VideoCaptureAPIs.DSHOW);
        if (capture.IsOpened()) return capture;

        capture.Dispose();
        return new VideoCapture(index);
    }

    // Not capture.Read(): that reports success whenever the Mat is non-empty, so with a reused buffer a camera
    // that has stopped delivering frames (e.g. after the PC sleeps) looks like an endless run of identical frames.
    static bool ReadFrame(VideoCapture capture, Mat frame) =>
        capture.Grab() && capture.Retrieve(frame) && !frame.Empty();

    // Sets (or clears, with null) the status text over the live view; safe from any thread
    static void SetLiveMessage(string? message)
    {
        liveMessage = message;
        try
        {
            uiInvoker?.BeginInvoke(() =>
            {
                if (liveLabel == null || liveLabel.IsDisposed) return;
                liveLabel.Text = message ?? "";
                liveLabel.Visible = message != null;
            });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // UI is shutting down
        }
    }

    static async Task StartVideoCapture()
    {
        // Buffers are allocated once and reused every iteration
        using Mat frame = new();
        using Mat small = new();
        using Mat gray = new();
        using Mat blurred = new();
        using Mat diff = new();
        using Mat previous = new();
        DateTime cooldownUntil = DateTime.MinValue;

        // Motion is measured on a half-size image, so the threshold is 1/4 of the full-size value
        const double scale = 0.5;
        const double baseMotionThreshold = 300000 * scale * scale;
        var blurSize = new OpenCvSharp.Size(5, 5);

        while (true)
        {
            try
            {
                // While paused the camera is released (its light goes off); it is reopened on resume
                if (isPaused)
                {
                    await Task.Delay(200);
                    continue;
                }

                int index = cameraIndex;
                SetLiveMessage("Starting camera...");
                using var capture = OpenCamera(index);
                if (!capture.IsOpened())
                {
                    SetCameraState(false);
                    SetLiveMessage("Camera not found - retrying...");
                    await Task.Delay(3000);
                    continue;
                }

                SetCameraState(true);
                bool hasPrevious = false;
                long failingSince = -1;  // TickCount64 of the first failed read in the current run of failures

                // Runs until paused, the camera is switched, or the camera stops delivering frames
                while (!isPaused && index == cameraIndex)
                {
                    if (!ReadFrame(capture, frame))
                    {
                        // Timed, not counted: a failed read returns at once on some backends but takes a second on DirectShow.
                        // Generous, because a camera can take a couple of seconds to deliver its first frame after opening.
                        long now = Environment.TickCount64;
                        if (failingSince < 0) failingSince = now;
                        if (now - failingSince >= StallTimeoutMs) break;  // Treat as disconnected and reopen
                        await Task.Delay(30);
                        continue;
                    }
                    failingSince = -1;

                    // Update the always-on view with the full-size color frame
                    if (ShowLiveView) UpdateLiveView(frame);

                    // Downscale, grayscale and blur to cut CPU cost and ignore tiny movements
                    Cv2.Resize(frame, small, new OpenCvSharp.Size(), scale, scale, InterpolationFlags.Area);
                    Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
                    Cv2.Blur(gray, blurred, blurSize);

                    bool inCooldown = DateTime.UtcNow < cooldownUntil;

                    if (hasPrevious && !inCooldown)
                    {
                        Cv2.Absdiff(previous, blurred, diff);
                        Cv2.Threshold(diff, diff, 25, 255, ThresholdTypes.Binary); // Filter out small changes
                        double motion = Cv2.Sum(diff).Val0;

                        if (motion > baseMotionThreshold * SensitivityMultipliers[sensitivityLevel])
                        {
                            FlashBorders(Color.Red);
                            if (!ShowLiveView) await ShowVideoFeedAsync(capture);

                            // No further alerts until the cooldown has passed
                            cooldownUntil = DateTime.UtcNow.AddSeconds(cooldownSeconds);
                            hasPrevious = false;
                            continue;
                        }
                    }

                    // Keep the latest frame as the reference (copy into a reused buffer; the image is small)
                    blurred.CopyTo(previous);
                    hasPrevious = true;

                    // Check faster while the live view needs smooth video; otherwise ~10 checks a second is plenty
                    await Task.Delay(ShowLiveView ? 30 : 100);
                }

                if (isPaused)
                {
                    SetLiveMessage("Paused");
                }
                else if (index == cameraIndex)
                {
                    // Frames stopped arriving: the camera was probably unplugged or went to sleep
                    SetCameraState(false);
                    SetLiveMessage("Camera disconnected - retrying...");
                    await Task.Delay(3000);
                }
                // else: a different camera was chosen, so loop around and open it straight away
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Capture error: {ex.Message}");
                SetCameraState(false);
                await Task.Delay(3000);
            }
        }
    }

    // Builds the four border forms for every screen once on the UI thread so a flash is just Show/Hide
    static void InitBorderForms()
    {
        flashTimer = new System.Windows.Forms.Timer { Interval = 200 };
        flashTimer.Tick += (s, e) =>
        {
            flashTimer.Stop();
            foreach (var (_, forms) in borderScreens)
                foreach (var f in forms) f.Hide();
        };

        BuildBorderForms();

        // Rebuild if monitors are added, removed or rearranged (the event arrives on another thread)
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (s, e) =>
        {
            try
            {
                uiInvoker?.BeginInvoke(() => BuildBorderForms());
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // UI is shutting down
            }
        };
    }

    static void BuildBorderForms()
    {
        flashTimer?.Stop();
        foreach (var (_, forms) in borderScreens)
            foreach (var f in forms) f.Dispose();
        borderScreens = [];

        var borderWidth = 40;  // Width of the red border
        foreach (var screen in Screen.AllScreens)
        {
            var b = screen.Bounds;

            // top, bottom, left, right
            Form[] forms =
            [
                CreateBorderForm(b.Left, b.Top, b.Width, borderWidth, Color.Red),
                CreateBorderForm(b.Left, b.Bottom - borderWidth, b.Width, borderWidth, Color.Red),
                CreateBorderForm(b.Left, b.Top, borderWidth, b.Height, Color.Red),
                CreateBorderForm(b.Right - borderWidth, b.Top, borderWidth, b.Height, Color.Red)
            ];
            foreach (var f in forms) _ = f.Handle;  // Create the native windows up front
            borderScreens.Add((screen.DeviceName, forms));
        }
    }

    // Non-blocking: shows the borders on the UI thread and hides them again after 200 ms
    static void FlashBorders(Color color)
    {
        try
        {
            uiInvoker?.BeginInvoke(() =>
            {
                if (flashTimer == null) return;

                // Which screens to flash
                string? onlyDevice = flashMode switch
                {
                    1 => Screen.FromRectangle(new Rectangle(globalX, globalY, globalWidth, globalHeight)).DeviceName,
                    2 => Screen.PrimaryScreen?.DeviceName,
                    _ => null  // All screens
                };

                foreach (var (device, forms) in borderScreens)
                {
                    if (onlyDevice != null && device != onlyDevice) continue;
                    foreach (var f in forms)
                    {
                        f.BackColor = color;
                        f.Show();
                    }
                }
                flashTimer.Stop();
                flashTimer.Start();  // Restart the 200 ms hide timer
            });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // UI is shutting down
        }
    }

    static Form CreateBorderForm(int x, int y, int width, int height, Color color)
    {
        return new LiveForm
        {
            ClickThrough = true,  // The flash should never block clicks
            FormBorderStyle = FormBorderStyle.None,
            BackColor = color,
            StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(x, y),
            Size = new System.Drawing.Size(width, height),
            TopMost = true,
            ShowInTaskbar = false
        };
    }

    static async Task ShowVideoFeedAsync(VideoCapture capture)
    {
        using Form videoFeedForm = new()
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(globalX, globalY),  // Configurable!
            Size = new System.Drawing.Size(globalWidth, globalHeight),  // Saved window size
            TopMost = true,
            ShowInTaskbar = false,
            BackColor = Color.Black
        };

        using PictureBox videoFeedBox = new()
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.StretchImage
        };

        videoFeedForm.Controls.Add(videoFeedBox);
        videoFeedForm.Show();

        // Ensure the form is displayed before proceeding
        Application.DoEvents();

        Mat frame = new();
        Bitmap? bitmap = null;

        for (int i = 0; i < 100; i++)  // Display the video feed for ~5 seconds at 20 FPS
        {
            if (!ReadFrame(capture, frame)) break;  // Camera stopped: close the popup, the capture loop reconnects

            // Convert Mat to Bitmap
            bitmap?.Dispose();  // Dispose the previous bitmap
            bitmap = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(frame);

            // Update the PictureBox on the UI thread
            videoFeedBox.Invoke((MethodInvoker)(() =>
            {
                videoFeedBox.Image?.Dispose();  // Dispose the previous image
                videoFeedBox.Image = bitmap;   // Assign the new frame
                videoFeedForm.TopMost = true;
                videoFeedForm.Refresh();
                Application.DoEvents();
            }));

            Task.Delay(50).Wait();  // 20 FPS
        }

        // Clean up
        videoFeedForm.Hide();
        videoFeedBox.Image?.Dispose();  // Dispose the last frame
        bitmap?.Dispose();  // Dispose the final bitmap
        frame.Dispose();  // Dispose Mat to free OpenCV resources
    }

    // Show or close the camera view: shown when "Always Show Camera" or Move Mode is on (UI thread only)
    static void ApplyAlwaysShow()
    {
        if (ShowLiveView)
        {
            if (liveForm != null) return;
            liveForm = new LiveForm
            {
                StartPosition = FormStartPosition.Manual,
                BackColor = Color.Black
            };
            liveForm.ApplyMode(moveMode, clickThrough, new Rectangle(globalX, globalY, globalWidth, globalHeight));
            liveForm.FormClosing += (s, e) =>
            {
                // The user closing the window (X / Alt+F4) never destroys it; in move mode it just ends move mode
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                if (moveMode)
                {
                    moveModeItem!.Checked = false;
                    moveMode = false;
                    ApplyMoveMode();
                }
            };
            livePictureBox = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.StretchImage };
            liveLabel = new Label
            {
                Dock = DockStyle.Fill,
                ForeColor = Color.White,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = liveMessage ?? "",
                Visible = liveMessage != null
            };
            livePictureBox.Controls.Add(liveLabel);
            liveForm.Controls.Add(livePictureBox);
            liveForm.Show();
        }
        else if (liveForm != null)
        {
            liveForm.Close();
            liveForm.Dispose();
            liveForm = null;
            livePictureBox = null;
            liveLabel = null;
        }
    }

    // Called after moveMode changes (UI thread only). Leaving move mode saves where the window was put.
    static void ApplyMoveMode()
    {
        if (liveForm != null && !moveMode && liveForm.FormBorderStyle != FormBorderStyle.None)
        {
            // If it was maximized/minimized (or snapped by a window manager), use the normal-state bounds
            var b = liveForm.WindowState == FormWindowState.Normal ? liveForm.Bounds : liveForm.RestoreBounds;
            globalX = b.X;
            globalY = b.Y;
            globalWidth = b.Width;
            globalHeight = b.Height;
            SavePosition();
        }

        ApplyAlwaysShow();  // Creates or closes the view as needed

        liveForm?.ApplyMode(moveMode, clickThrough, new Rectangle(globalX, globalY, globalWidth, globalHeight));
    }

    // Called from the capture thread
    static void UpdateLiveView(Mat frame)
    {
        if (uiInvoker == null) return;

        // First frame: clear the status text
        if (liveMessage != null) SetLiveMessage(null);

        // Drop this frame if the UI thread hasn't drawn the previous one yet, so capture never stalls
        if (Interlocked.CompareExchange(ref liveUpdatePending, 1, 0) != 0) return;

        Bitmap bmp = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(frame);
        try
        {
            uiInvoker.BeginInvoke(() =>
            {
                try
                {
                    if (livePictureBox == null || livePictureBox.IsDisposed)
                    {
                        bmp.Dispose();
                        return;
                    }
                    var old = livePictureBox.Image;
                    livePictureBox.Image = bmp;
                    old?.Dispose();
                }
                finally
                {
                    Interlocked.Exchange(ref liveUpdatePending, 0);
                }
            });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            bmp.Dispose();
            Interlocked.Exchange(ref liveUpdatePending, 0);
        }
    }

    // Function to load settings from a JSON file
    static void LoadPosition()
    {
        if (!File.Exists(SettingsFile)) return;

        try
        {
            string json = File.ReadAllText(SettingsFile);
            var position = JsonSerializer.Deserialize<Position>(json);
            if (position == null) return;

            alwaysShowCamera = position.AlwaysShowCamera;
            clickThrough = position.ClickThrough;
            if (position.CooldownSeconds >= 1) cooldownSeconds = position.CooldownSeconds;  // Older files have none
            if (position.CameraIndex is >= 0 and <= 4) cameraIndex = position.CameraIndex;
            if (position.SensitivityLevel is >= 0 and <= 4) sensitivityLevel = position.SensitivityLevel;
            if (position.FlashMode is >= 0 and <= 2) flashMode = position.FlashMode;
            globalX = position.X;
            globalY = position.Y;
            // Older files have no size; keep the defaults in that case
            if (position.Width >= 100 && position.Height >= 100)
            {
                globalWidth = position.Width;
                globalHeight = position.Height;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Unreadable settings file: carry on with the defaults
        }
    }

    // Function to save settings to a JSON file
    public static void SavePosition()
    {
        var position = new Position
        {
            X = globalX,
            Y = globalY,
            Width = globalWidth,
            Height = globalHeight,
            AlwaysShowCamera = alwaysShowCamera,
            ClickThrough = clickThrough,
            CooldownSeconds = cooldownSeconds,
            CameraIndex = cameraIndex,
            SensitivityLevel = sensitivityLevel,
            FlashMode = flashMode
        };

        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(position));
    }

    // Class for storing the settings (defaults apply when a setting is missing from an older file)
    public class Position
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool AlwaysShowCamera { get; set; }
        public bool ClickThrough { get; set; }
        public int CooldownSeconds { get; set; }
        public int CameraIndex { get; set; } = 1;
        public int SensitivityLevel { get; set; } = 2;
        public int FlashMode { get; set; } = 0;
    }
}

// Borderless topmost view that doesn't steal focus when shown and can optionally ignore mouse clicks
class LiveForm : Form
{
    private const int WS_EX_TRANSPARENT = 0x20;
    private bool clickThrough;

    protected override bool ShowWithoutActivation => true;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool ClickThrough
    {
        get => clickThrough;
        set
        {
            if (clickThrough == value) return;
            clickThrough = value;
            // A layered window (any opacity below 1) plus WS_EX_TRANSPARENT lets clicks fall through
            Opacity = value ? 0.99 : 1.0;
            if (IsHandleCreated) RecreateHandle();
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (clickThrough) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    // Move mode: a normal framed window (title bar, taskbar button, resizable, snappable by window managers).
    // Otherwise: the borderless overlay. Bounds are the outer bounds in both cases.
    public void ApplyMode(bool moveMode, bool clickThroughWanted, Rectangle bounds)
    {
        WindowState = FormWindowState.Normal;
        ClickThrough = !moveMode && clickThroughWanted;
        FormBorderStyle = moveMode ? FormBorderStyle.Sizable : FormBorderStyle.None;
        MinimizeBox = moveMode;
        MaximizeBox = moveMode;
        ShowInTaskbar = moveMode;
        MinimumSize = moveMode ? new Size(160, 120) : Size.Empty;
        TopMost = !moveMode;  // A plain window in move mode behaves like any other for snapping tools
        Text = moveMode ? "Camera Position - move/resize this window, then untick Move Mode in the tray to save" : "";
        Bounds = bounds;
        if (moveMode && IsHandleCreated) Activate();
    }
}
