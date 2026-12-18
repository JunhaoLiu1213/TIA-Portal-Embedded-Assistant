using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using UI = System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TiaAssistant.AddIn
{
    public partial class PetWindow : Window
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private const double PetSize = 96;
        private const double WindowWidth = 400;
        private const double WindowHeight = 450;
        private const double PanelWidth = 396;
        private const double PanelHeight = 248;
        private const int WmDpiChanged = 0x02E0;
        private const string TiaProcessName = "Siemens.Automation.Portal";
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoCopyBits = 0x0100;

        private enum PetState
        {
            Idle,
            Thinking,
            Happy,
            Oops,
            Working,
            Explaining,
            Sleeping
        }

        private const int SleepAfterSeconds = 60;

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern int GetMessagePos();

        private static POINT MouseMessagePosition()
        {
            var pos = GetMessagePos();
            return new POINT { X = unchecked((short)pos), Y = unchecked((short)(pos >> 16)) };
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint flags);



        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr module,
            WinEventDelegate handler,
            uint processId,
            uint threadId,
            uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        private delegate void WinEventDelegate(
            IntPtr hook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint threadId,
            uint eventTime);

        private const uint EventObjectLocationChange = 0x800B;
        private const uint WineventOutOfContext = 0x0000;
        private const uint WineventSkipOwnProcess = 0x0002;

        private readonly Dictionary<PetState, ImageSource> _images = new Dictionary<PetState, ImageSource>();
        private static readonly Dictionary<string, ImageSource> ImageCache = new Dictionary<string, ImageSource>();
        private ChatMessageBox _lastMessage;
        private string _lastRawMessage;
        private int _messageSize;
        private string _historyScope;
        private readonly List<ChatTurn> _history = new List<ChatTurn>();

        private bool _moved;
        private bool _busy;
        private CancellationTokenSource _chatStop;
        private bool _writeInFlight;
        private bool _stopRequested;

        private void OnStopTask(object sender, RoutedEventArgs e)
        {
            if (_chatStop == null || _writeInFlight || _stopRequested) return;
            _stopRequested = true;
            StopTask.IsEnabled = false;
            StatusText.Text = "正在停止…";
            _chatStop.Cancel();
        }
        private bool _expanded;
        private bool _dragging;
        private bool _flipped;
        private bool _panelRight = true;
        private bool _panelBelow = true;
        private double _anchorX;
        private double _anchorY;
        private bool _anchorValid;
        private bool _placeAfterRestore;

        private double _petLeft;
        private double _petTop;
        private POINT _dragStartScreen;
        private double _dragStartLeft;
        private double _dragStartTop;
        private (double Left, double Top, double Right, double Bottom) _dragArea;
        private int _lastWindowX = int.MinValue;
        private int _lastWindowY = int.MinValue;

        private DispatcherTimer _follow;
        private DispatcherTimer _idleTimer;
        private DispatcherTimer _bubbleTimer;
        private DispatcherTimer _animResume;
        private DispatcherTimer _turnShowTimer;
        private DispatcherTimer _turnRepaintTimer;
        private IntPtr _owner = IntPtr.Zero;
        private IntPtr _ownerHook = IntPtr.Zero;
        private WinEventDelegate _ownerHookProc;
        private bool _syncQueued;
        private double _petScale = 1.0;
        private SelectionInfo _selection = SelectionInfo.Empty;
        private BluePetAnimator _animator;
        private readonly List<BlockSearch.Choice> _localChoices = new List<BlockSearch.Choice>();
        private string _lastReadOperation;
        private BridgeRequestData _lastReadData;
        private byte[] _pendingImage;
        private string _pendingImageSource;
        private PetState _petState = PetState.Idle;
        private DateTime _lastActivityUtc = DateTime.UtcNow;
        private DispatcherTimer _sleepTimer;
        private int _downClickCount = 1;

        public bool StartExpanded { get; set; }

        private double ScaledPetSize => PetSize * _petScale;
        private double ScaledPanelWidth => ChatPanel.Width > 0 ? ChatPanel.Width : PanelWidth;
        private double ScaledPanelHeight => ChatPanel.Height > 0 ? ChatPanel.Height : PanelHeight;
        private bool Compact => !_expanded && Bubble.Visibility != Visibility.Visible;
        private double LayoutWidth => ScaledPetSize + 4 + ScaledPanelWidth;
        private double LayoutHeight => ScaledPetSize + 4 + ScaledPanelHeight;
        private double ScaledWindowWidth => LayoutWidth;
        private double ScaledWindowHeight => LayoutHeight;
        private double PetOffsetX => _panelRight ? 0 : ScaledPanelWidth + 4;
        private double PetOffsetY => _panelBelow ? 0 : ScaledPanelHeight + 4;

        public PetWindow()
        {
            InitializeComponent();
            BuildQuickMenu();
            DataObject.AddPastingHandler(Input, OnInputPasting);

            _animator = new BluePetAnimator(PetImage);
            _animator.Completed += OnBluePetCompleted;
            Input.TextChanged += (s, e) => TouchActivity();

            BuildImages();
            SetState(PetState.Idle);
            ApplyAgentName();
            RefreshSelection();

            Append("想检查哪段程序？可以先列出程序块，或告诉我块名和网络号。");

            SourceInitialized += OnSourceInitialized;
            Loaded += OnLoaded;
            Closing += OnClosing;
        }

        #region 图像

        private void BuildImages()
        {
            _images[PetState.Idle] = LoadPng("idle", "DSniang1.png") ?? CreateFace(Color.FromRgb(0x8F, 0xD0, 0x7F), Color.FromRgb(0x5A, 0x9C, 0x4E), 0);
            _images[PetState.Thinking] = LoadPng("thinking", "DSniang1.png") ?? CreateFace(Color.FromRgb(0x8F, 0xB8, 0xD8), Color.FromRgb(0x4E, 0x7F, 0xA8), 1);
            _images[PetState.Happy] = LoadPng("happy", "DSniang02.png") ?? CreateFace(Color.FromRgb(0xF2, 0xC1, 0x4E), Color.FromRgb(0xC0, 0x93, 0x2B), 0);
            _images[PetState.Oops] = LoadPng("oops", "DSniang1.png") ?? CreateFace(Color.FromRgb(0xE0, 0x8A, 0x5B), Color.FromRgb(0xB0, 0x60, 0x34), 2);
        }

        private static ImageSource LoadPng(string state, string fallback)
        {
            var character = AgentsStore.Current.Ui.Character;
            if (!string.IsNullOrWhiteSpace(character)
                && character != "whale"
                && character != "dsniang")
            {
                var path = Path.Combine(AppPaths.CharactersDir, character + ".png");
                if (File.Exists(path))
                {
                    try
                    {
                        var custom = new BitmapImage();
                        custom.BeginInit();
                        custom.CacheOption = BitmapCacheOption.OnLoad;
                        custom.UriSource = new Uri(path, UriKind.Absolute);
                        custom.EndInit();
                        custom.Freeze();
                        return custom;
                    }
                    catch
                    {
                    }
                }
            }

            foreach (var name in new[] { "pet-" + state + ".png", fallback })
            {
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (ImageCache.TryGetValue(name, out var cached))
                {
                    return cached;
                }

                try
                {
                    var uri = new Uri(
                        "pack://application:,,,/TiaAssistant.PetHost;component/Assets/" + name,
                        UriKind.Absolute);
                    var image = new BitmapImage(uri);
                    image.Freeze();
                    ImageCache[name] = image;
                    return image;
                }
                catch
                {
                }
            }

            return null;
        }

        private static DrawingImage CreateFace(Color body, Color outline, int mood)
        {
            var group = new DrawingGroup();

            var bodyBrush = new SolidColorBrush(body);
            bodyBrush.Freeze();
            var outlinePen = new Pen(new SolidColorBrush(outline), 4);
            outlinePen.Freeze();
            group.Children.Add(new GeometryDrawing(bodyBrush, outlinePen, new EllipseGeometry(new Point(128, 128), 122, 122)));

            group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(92, 110), 20, 20)));
            group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(164, 110), 20, 20)));

            var pupil = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            pupil.Freeze();
            group.Children.Add(new GeometryDrawing(pupil, null, new EllipseGeometry(new Point(95, 113), 9, 9)));
            group.Children.Add(new GeometryDrawing(pupil, null, new EllipseGeometry(new Point(161, 113), 9, 9)));

            var mouthFigure = new PathFigure
            {
                StartPoint = new Point(98, 168),
                IsClosed = false
            };

            if (mood == 0)
            {
                mouthFigure.Segments.Add(new QuadraticBezierSegment(new Point(128, 196), new Point(158, 168), true));
            }
            else if (mood == 1)
            {
                mouthFigure.Segments.Add(new LineSegment(new Point(158, 172), true));
            }
            else
            {
                mouthFigure.Segments.Add(new QuadraticBezierSegment(new Point(128, 148), new Point(158, 172), true));
            }

            var mouth = new PathGeometry();
            mouth.Figures.Add(mouthFigure);
            mouth.Freeze();

            var mouthPen = new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), 6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            mouthPen.Freeze();
            group.Children.Add(new GeometryDrawing(null, mouthPen, mouth));

            if (mood == 1)
            {
                var dot = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
                dot.Freeze();
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(186, 62), 9, 9)));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(210, 52), 9, 9)));
                group.Children.Add(new GeometryDrawing(dot, null, new EllipseGeometry(new Point(234, 62), 9, 9)));
            }

            group.Freeze();
            return new DrawingImage(group);
        }

        private void SetState(PetState state)
        {
            _petState = state;
            if (state == PetState.Idle) _lastActivityUtc = DateTime.UtcNow;
            if (BluePetAnimator.IsDynamic)
            {
                if (_animator.Play(BluePetSkinState(state))) return;
            }

            _animator.Stop();
            _animator.Present(_images[StaticPetVisual(state)]);
        }

        private static string BluePetSkinState(PetState state)
        {
            switch (state)
            {
                case PetState.Thinking:
                    return "think";
                case PetState.Happy:
                    return "success";
                case PetState.Oops:
                    return "error";
                case PetState.Working:
                    return "work";
                case PetState.Explaining:
                    return "explain";
                case PetState.Sleeping:
                    return "sleep";
                default:
                    return "idle";
            }
        }

        private static PetState StaticPetVisual(PetState state)
        {
            switch (state)
            {
                case PetState.Working:
                    return PetState.Thinking;
                case PetState.Explaining:
                    return PetState.Happy;
                case PetState.Sleeping:
                    return PetState.Idle;
                default:
                    return state;
            }
        }

        private void OnBluePetCompleted(string stateId)
        {
            if (stateId == "click" || stateId == "wave")
            {
                if (_petState != PetState.Sleeping)
                {
                    _animator.Play(BluePetSkinState(_petState));
                    return;
                }
            }

            if (_petState == PetState.Happy)
            {
                SetState(_busy ? PetState.Working : PetState.Idle);
            }
            else if (_petState == PetState.Oops || _petState == PetState.Sleeping)
            {
                SetState(_busy ? PetState.Working : PetState.Idle);
            }
        }

        private void TouchActivity()
        {
            _lastActivityUtc = DateTime.UtcNow;
            if (_petState == PetState.Sleeping && !_busy && !_writeInFlight)
            {
                SetState(PetState.Idle);
            }
        }

        private void StartSleepTimer()
        {
            if (_sleepTimer != null) return;
            _sleepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _sleepTimer.Tick += OnSleepTick;
            _sleepTimer.Start();
        }

        private void StopSleepTimer()
        {
            if (_sleepTimer == null) return;
            _sleepTimer.Stop();
            _sleepTimer = null;
        }

        private void OnSleepTick(object sender, EventArgs e)
        {
            if (_busy || _writeInFlight || _dragging || _reviewResult != null)
            {
                // 任务期间不睡；任务结束后从这一刻起重新计 60 秒。
                _lastActivityUtc = DateTime.UtcNow;
                return;
            }

            if (!BluePetAnimator.IsDynamic) return;
            if (_petState != PetState.Idle) return;
            if ((DateTime.UtcNow - _lastActivityUtc).TotalSeconds < SleepAfterSeconds) return;
            EnterSleep();
        }

        private void EnterSleep()
        {
            if (_busy || _writeInFlight || _petState != PetState.Idle) return;
            SetState(PetState.Sleeping);
            ShowStatusBubble("睡着了…", 2400);
        }

        private void PerformSingleClick()
        {
            TouchActivity();
            // 单击小博：弹跳的同时也能收起已展开的聊天框（右上角“收起”按钮仍保留）。
            // 双击时第一击会先收起，第二击命中 PerformDoubleClick 会重新展开，最终仍是打开聊天。
            if (_expanded)
            {
                TogglePanel();
            }
            PlayClickSound();
            // 小博的 click 是 16 帧×50ms 的单次弹跳；旧皮肤没有 click 动作时仍用原有弹性缩放。
            if (!_animator.PlayOnce("click"))
            {
                BouncePet();
            }
        }

        private void PerformDoubleClick()
        {
            TouchActivity();
            // 第一次点击的弹跳已立刻开始；第二击到来时直接收回弹跳并打开聊天，
            // 不再为等“是不是双击”而拖慢单击反馈。
            if (BluePetAnimator.IsDynamic && _petState == PetState.Idle)
            {
                _animator.Play(BluePetSkinState(PetState.Idle));
            }
            if (!_expanded) TogglePanel();
            Input.Focus();
        }

        private static string WorkBubbleForTool(string name)
        {
            switch (name)
            {
                case "compile":
                    return "正在编译…";
                case "search_knowledge":
                    return "正在检索知识库…";
                case "read_block":
                case "read_block_xml":
                case "describe_db":
                case "read_active_lad":
                case "list_blocks":
                case "find_blocks":
                    return "正在读取工程…";
                case "trace_variable":
                    return "正在追踪变量…";
                case "insert_network":
                case "patch_block":
                case "write_block_xml":
                case "write_scl_source":
                case "create_block":
                case "delete_block":
                case "revert_block":
                    return "正在修改工程…";
                default:
                    return "正在检查工程…";
            }
        }

        /// <summary>工具刚结束时的桌宠状态：读/查/编译进行中=work，失败=error，编译或写入成功=success，之后等模型=think。</summary>
        private void OnToolFinished(string name, ToolResult result)
        {
            if (result == null) return;
            var skipped = result.Code == "USER_CANCELLED" || result.Code == "READ_ONLY"
                          || result.Code == "NO_CHANGE" || result.PreviewOnly;
            var failed = result.RolledBack || result.Stop || !string.IsNullOrEmpty(result.Code);
            if (failed && !skipped)
            {
                SetState(PetState.Oops);
                ShowStatusBubble(name == "compile" ? "编译失败！" : "发现错误…", 3200);
                ScheduleIdle(2600);
                return;
            }

            if (name == "compile" && !failed)
            {
                SetState(PetState.Happy);
                ShowStatusBubble("编译成功！", 3000);
                ScheduleIdle(1800);
                return;
            }

            if (result.Wrote && !result.RolledBack)
            {
                SetState(PetState.Happy);
                ShowStatusBubble("任务成功！", 3000);
                ScheduleIdle(1800);
                return;
            }

            SetState(PetState.Thinking);
            ShowStatusBubble("正在思考…");
        }

        private void UpdateFlip()
        {
            var area = TiaClientDip();
            var petSize = ScaledPetSize;
            var centerX = _petLeft + petSize / 2;
            var line = (area.Left + area.Right) / 2;
            const double band = 8;

            bool flipped;
            if (_petLeft <= area.Left + 2)
            {
                flipped = true;
            }
            else if (_petLeft + petSize >= area.Right - 2)
            {
                flipped = false;
            }
            else if (!_flipped && centerX < line - band)
            {
                flipped = true;
            }
            else if (_flipped && centerX > line + band)
            {
                flipped = false;
            }
            else
            {
                flipped = _flipped;
            }

            if (flipped == _flipped)
            {
                return;
            }

            _flipped = flipped;
            _animator.Face(flipped);
            PetImage.InvalidateVisual();
        }

        #endregion

        #region 生命周期

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source != null)
            {
                source.AddHook(WndProc);
                if (source.CompositionTarget != null)
                    source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ApplyUiSettings();

            _placeAfterRestore = IsIconic(_owner);
            if (_placeAfterRestore || !LoadPosition())
            {
                var area = TiaClientDip();
                _petLeft = area.Right - PetSize - 40;
                _petTop = area.Bottom - PetSize - 70;
            }

            ApplyLayout(false);
            UpdateFlip();
            PositionBubble();

            _follow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _follow.Tick += (s, args) => FollowOwner();
            _follow.Start();

            if (StartExpanded)
            {
                OpenPanel();
            }

            StartSleepTimer();
            PlayStartupGreeting();
        }

        private void PlayStartupGreeting()
        {
            if (!BluePetAnimator.IsDynamic) return;
            _lastActivityUtc = DateTime.UtcNow;
            _animator.PlayOnce("wave");
        }

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            StopSleepTimer();
            CompleteReview(false);
            _settings?.Close();
            if (!_placeAfterRestore) SavePosition();

            if (_ownerHook != IntPtr.Zero)
            {
                UnhookWinEvent(_ownerHook);
                _ownerHook = IntPtr.Zero;
            }

            if (_follow != null)
            {
                _follow.Stop();
                _follow = null;
            }

            if (_idleTimer != null)
            {
                _idleTimer.Stop();
                _idleTimer = null;
            }

            if (_animResume != null)
            {
                _animResume.Stop();
                _animResume = null;
            }

            if (_turnShowTimer != null)
            {
                _turnShowTimer.Stop();
                _turnShowTimer = null;
            }

            if (_turnRepaintTimer != null)
            {
                _turnRepaintTimer.Stop();
                _turnRepaintTimer = null;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmDpiChanged)
            {
                Dispatcher.BeginInvoke(new Action(() => ApplyLayout(true)), DispatcherPriority.Loaded);
            }

            return IntPtr.Zero;
        }

        private void FollowOwner()
        {
            if (!EmbeddedChild.Valid(new WindowInteropHelper(this).Handle, _owner))
            {
                Close();
                return;
            }
            if (IsIconic(_owner)) return;
            EmbeddedChild.KeepAboveEditors(this, _settings, _owner);
            if (_settings != null) EmbeddedChild.Center(_settings, _owner);

            if (_dragging)
            {
                // 兜底：鼠标已松开但 OnPetUp 没收到（拖出窗口/捕获丢失），在这里补一次收尾
                if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
                {
                    FinishDrag();
                }

                return;
            }

            SyncToOwner();
        }

        private void EnsureOwnerHook()
        {
            if (_ownerHook != IntPtr.Zero || _owner == IntPtr.Zero)
            {
                return;
            }

            uint processId;
            GetWindowThreadProcessId(_owner, out processId);
            if (processId == 0)
            {
                return;
            }

            if (_ownerHookProc == null)
            {
                _ownerHookProc = OnOwnerLocationChanged;
            }

            _ownerHook = SetWinEventHook(
                EventObjectLocationChange,
                EventObjectLocationChange,
                IntPtr.Zero,
                _ownerHookProc,
                processId,
                0,
                WineventOutOfContext | WineventSkipOwnProcess);
        }

        private void OnOwnerLocationChanged(
            IntPtr hook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint threadId,
            uint eventTime)
        {
            // 只关心博途主窗口本体的移动/缩放，忽略子控件与弹出层
            if (hwnd != _owner || idObject != 0 || _syncQueued)
            {
                return;
            }

            // 直接在回调里同步，避免再经一次 Dispatcher 排队而多出一帧延迟
            _syncQueued = true;
            try
            {
                SyncToOwner();
            }
            finally
            {
                _syncQueued = false;
            }
        }

        private void SyncToOwner()
        {
            if (_dragging || _owner == IntPtr.Zero || !IsWindow(_owner) || IsIconic(_owner))
            {
                return;
            }

            if (!TryTiaClientDip(out var area))
            {
                return;
            }

            if (_placeAfterRestore)
            {
                _placeAfterRestore = false;
                if (!LoadPosition())
                {
                    _petLeft = area.Right - ScaledPetSize - 40;
                    _petTop = area.Bottom - ScaledPetSize - 70;
                }
                ClampToArea(area, false, true);
                UpdateFlip();
                _anchorValid = false;
            }
            if (_anchorValid)
            {
                _petLeft = area.Left + _anchorX;
                _petTop = area.Top + _anchorY;
            }

            // 跟随过程中保持面板朝向稳定，避免拖动博途时面板来回翻转
            ClampToArea(area, true, true);

            _anchorX = _petLeft - area.Left;
            _anchorY = _petTop - area.Top;
            _anchorValid = true;
        }

        #endregion

        #region Owner 与坐标

        internal static IntPtr ResolveOwner()
        {
            var found = IntPtr.Zero;
            foreach (var process in Process.GetProcessesByName(TiaProcessName))
            using (process)
            {
                try
                {
                    var h = process.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    var title = ReadTitle(h);
                    if (!IsPortalTitle(title) && !IsV21ProjectPath(title)) continue;
                    if (found != IntPtr.Zero) throw new ApplicationException("多个博途主窗口，无法确定嵌入目标");
                    found = h;
                }
                catch (InvalidOperationException) { }
            }
            return found;
        }

        private static bool IsPlausibleMainWindow(IntPtr handle)
        {
            return IsPlausibleTitle(ReadTitle(handle));
        }

        // V21 exposes the full project path without .ap21 after opening a project.
        private static bool IsV21ProjectPath(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            var path = title.TrimEnd(' ', '*');
            if (!Regex.IsMatch(path, @"^[A-Za-z]:\\") || path.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
                return false;
            return System.IO.File.Exists(path.EndsWith(".ap21", StringComparison.OrdinalIgnoreCase)
                ? path : path + ".ap21");
        }

        private static bool IsPortalTitle(string title)
        {
            return IsPlausibleTitle(title) &&
                   (string.Equals(title.Trim(), "Siemens", StringComparison.OrdinalIgnoreCase)
                    || title.IndexOf("TIA Portal", StringComparison.OrdinalIgnoreCase) >= 0
                    || title.IndexOf("Totally Integrated Automation Portal", StringComparison.OrdinalIgnoreCase) >= 0
                    || Regex.IsMatch(title, @"^Siemens\s*[-–]", RegexOptions.IgnoreCase)
                    || title.Contains("博途"));
        }

        private static bool IsPlausibleTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return false;
            }

            return title.IndexOf("Splash", StringComparison.OrdinalIgnoreCase) < 0
                   && title.IndexOf("Loading", StringComparison.OrdinalIgnoreCase) < 0
                   && title.IndexOf("启动", StringComparison.Ordinal) < 0
                   && title.IndexOf("正在", StringComparison.Ordinal) < 0;
        }

        private static string ReadTitle(IntPtr handle)
        {
            try
            {
                var buffer = new StringBuilder(512);
                GetWindowText(handle, buffer, buffer.Capacity);
                return buffer.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        internal void Mount(IntPtr parent)
        {
            _owner = parent;
            EmbeddedChild.Attach(this, parent);
            EnsureOwnerHook();
            Show();
            EmbeddedChild.Check(this, parent);
        }

        private (double Left, double Top, double Right, double Bottom) TiaClientDip()
        {
            var scale = GetDipScale();

            var handle = _owner != IntPtr.Zero ? _owner : IntPtr.Zero;
            RECT client;
            if (handle != IntPtr.Zero && GetClientRect(handle, out client))
            {
                var origin = new POINT();
                if (ClientToScreen(handle, ref origin))
                {
                    var result = (
                        origin.X * scale,
                        origin.Y * scale,
                        (origin.X + client.Right) * scale,
                        (origin.Y + client.Bottom) * scale);
                    if (IsAreaSane(result))
                    {
                        return result;
                    }
                }
            }

            return (0, 0, WindowWidth, WindowHeight);
        }

        private bool TryTiaClientDip(out (double Left, double Top, double Right, double Bottom) area)
        {
            area = default;

            if (_owner == IntPtr.Zero)
            {
                return false;
            }

            var scale = GetDipScale();

            RECT client;
            if (!GetClientRect(_owner, out client) || client.Right <= 0 || client.Bottom <= 0)
            {
                return false;
            }

            var origin = new POINT();
            if (!ClientToScreen(_owner, ref origin))
            {
                return false;
            }

            var result = (
                origin.X * scale,
                origin.Y * scale,
                (origin.X + client.Right) * scale,
                (origin.Y + client.Bottom) * scale);
            if (!IsAreaSane(result))
            {
                return false;
            }

            area = result;
            return true;
        }

        private double GetDipScale()
        {
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source != null && source.CompositionTarget != null)
            {
                return source.CompositionTarget.TransformFromDevice.M11;
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            return dpi.DpiScaleX > 0 ? 1.0 / dpi.DpiScaleX : 1.0;
        }

        private static bool IsAreaSane((double Left, double Top, double Right, double Bottom) area)
        {
            var vLeft = SystemParameters.VirtualScreenLeft;
            var vTop = SystemParameters.VirtualScreenTop;
            var vRight = vLeft + SystemParameters.VirtualScreenWidth;
            var vBottom = vTop + SystemParameters.VirtualScreenHeight;

            return area.Right > vLeft
                && area.Left < vRight
                && area.Bottom > vTop
                && area.Top < vBottom
                && !double.IsNaN(area.Left)
                && !double.IsNaN(area.Top)
                && !double.IsNaN(area.Right)
                && !double.IsNaN(area.Bottom);
        }

        private Rect CurrentVisualBox()
        {
            var petSize = ScaledPetSize;
            var gap = 4 * _petScale;

            var petX = _panelRight ? 0 : ScaledPanelWidth + gap;
            var petY = _panelBelow ? 0 : ScaledPanelHeight + gap;
            var panelX = _panelRight ? petSize + gap : 0;
            var panelY = _panelBelow ? petSize + gap : 0;

            var petRect = new Rect(petX, petY, petSize, petSize);

            if (!_expanded)
            {
                return petRect;
            }

            return Rect.Union(petRect, new Rect(panelX, panelY, ScaledPanelWidth, ScaledPanelHeight));
        }

        private void ApplyLayout(bool keepSides)
        {
            ClampToArea(TiaClientDip(), keepSides, true);
        }

        private void ChooseSides((double Left, double Top, double Right, double Bottom) area)
        {
            if (area.Right <= area.Left || area.Bottom <= area.Top)
            {
                return;
            }

            var petSize = ScaledPetSize;
            var panelWidth = ScaledPanelWidth;
            var panelHeight = ScaledPanelHeight;

            var roomRight = area.Right - (_petLeft + petSize);
            var roomLeft = _petLeft - area.Left;
            var roomBelow = area.Bottom - (_petTop + petSize);
            var roomAbove = _petTop - area.Top;

            var fitsBelow = roomBelow >= panelHeight;
            var fitsAbove = roomAbove >= panelHeight;
            var fitsRight = roomRight >= panelWidth;
            var fitsLeft = roomLeft >= panelWidth;

            if (fitsBelow || fitsAbove)
            {
                _panelBelow = fitsBelow;
                _panelRight = roomRight >= roomLeft;
            }
            else if (fitsRight || fitsLeft)
            {
                _panelRight = fitsRight;
                _panelBelow = roomBelow >= roomAbove;
            }
            else
            {
                _panelRight = roomRight >= roomLeft;
                _panelBelow = roomBelow >= roomAbove;
            }
        }

        private void ClampToArea(
            (double Left, double Top, double Right, double Bottom) area,
            bool keepSides,
            bool clampWindow)
        {
            var gap = AgentsStore.Current.Ui.ScrollGapPx;
            if (gap > 0)
            {
                area.Right -= gap;
            }

            if (area.Right <= area.Left || area.Bottom <= area.Top)
            {
                return;
            }

            _petLeft = Math.Min(Math.Max(_petLeft, area.Left), area.Right - ScaledPetSize);
            _petTop = Math.Min(Math.Max(_petTop, area.Top), area.Bottom - ScaledPetSize);

            var oldRight = _panelRight;
            var oldBelow = _panelBelow;

            if (!keepSides)
            {
                ChooseSides(area);
            }

            var sidesChanged = _panelRight != oldRight || _panelBelow != oldBelow;
            if (sidesChanged)
            {
                // 换边会改窗口尺寸并触发重排；先冻结画面，避免重排期间换帧留下旧帧
                PauseAnimWhileMoving();
            }

            SyncPanelSides();
            ApplyWindowSize();

            var windowLeft = _petLeft - PetOffsetX;
            var windowTop = _petTop - PetOffsetY;

            if (clampWindow && !Compact)
            {
                var windowWidth = ScaledWindowWidth;
                var windowHeight = ScaledWindowHeight;

                if (area.Right - area.Left >= windowWidth)
                {
                    windowLeft = Math.Min(Math.Max(windowLeft, area.Left), area.Right - windowWidth);
                }
                else
                {
                    windowLeft = area.Left;
                }

                if (area.Bottom - area.Top >= windowHeight)
                {
                    windowTop = Math.Min(Math.Max(windowTop, area.Top), area.Bottom - windowHeight);
                }
                else
                {
                    windowTop = area.Top;
                }

                _petLeft = windowLeft + PetOffsetX;
                _petTop = windowTop + PetOffsetY;
            }

            if (sidesChanged)
            {
                UpdateLayout();

            }

            MoveWindowTo(windowLeft, windowTop);
        }

        private void SyncPanelSides()
        {
            var petH = _panelRight ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            var petV = _panelBelow ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            var panelH = _panelRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            var panelV = _panelBelow ? VerticalAlignment.Bottom : VerticalAlignment.Top;

            if (Pet.HorizontalAlignment != petH)
            {
                Pet.HorizontalAlignment = petH;
            }

            if (Pet.VerticalAlignment != petV)
            {
                Pet.VerticalAlignment = petV;
            }

            if (ChatPanel.HorizontalAlignment != panelH)
            {
                ChatPanel.HorizontalAlignment = panelH;
            }

            if (ChatPanel.VerticalAlignment != panelV)
            {
                ChatPanel.VerticalAlignment = panelV;
            }

            PositionDot(TailLarge, ScaledPetSize - 1);
            PositionDot(TailSmall, ScaledPetSize - 12);
            ChatPanel.RenderTransformOrigin = new Point(_panelRight ? 0 : 1, _panelBelow ? 0 : 1);
            PositionGrip();
            PositionBubble();
        }

        private void PositionDot(FrameworkElement dot, double inset)
        {
            dot.HorizontalAlignment = Pet.HorizontalAlignment;
            dot.VerticalAlignment = Pet.VerticalAlignment;
            dot.Margin = new Thickness(_panelRight ? inset : 0, _panelBelow ? inset : 0,
                _panelRight ? 0 : inset, _panelBelow ? 0 : inset);
        }

        private void PositionGrip()
        {
            ResizeGrip.HorizontalAlignment = _panelRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            ResizeGrip.VerticalAlignment = _panelBelow ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            ResizeGrip.Cursor = _panelRight == _panelBelow
                ? Cursors.SizeNWSE
                : Cursors.SizeNESW;
        }

        private void ApplyUiSettings()
        {
            var ui = AgentsStore.Current.Ui;

            bool legacy = ui.ChatWidth == 260 && ui.ChatHeight == 300;
            ChatPanel.Width = legacy ? PanelWidth : Math.Max(292, ui.ChatWidth);
            ChatPanel.Height = legacy ? PanelHeight : Math.Max(228, ui.ChatHeight);

            var scale = ui.PetScale;
            _petScale = scale < 0.6 ? 0.6 : (scale > 2.0 ? 2.0 : scale);

            Pet.Width = ScaledPetSize;
            Pet.Height = ScaledPetSize;
            PetImage.Width = ScaledPetSize;
            PetImage.Height = ScaledPetSize;

            ApplyWindowSize();

            PetScaleTransform.ScaleX = 1;
            PetScaleTransform.ScaleY = 1;

            MenuButton.Visibility = ui.HideMenuButton
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void OnResizeGrip(object sender, DragDeltaEventArgs e)
        {
            // 把手在远离头像的一角，向该角外侧拖动才是放大
            var dw = _panelRight ? e.HorizontalChange : -e.HorizontalChange;
            var dh = _panelBelow ? e.VerticalChange : -e.VerticalChange;

            var width = ChatPanel.Width + dw;
            var height = ChatPanel.Height + dh;

            ChatPanel.Width = Math.Max(292, Math.Min(820, width));
            ChatPanel.Height = Math.Max(228, Math.Min(640, height));

            ApplyWindowSize();
            ApplyLayout(true);
        }

        private void OnResizeGripDone(object sender, DragCompletedEventArgs e)
        {
            var ui = AgentsStore.Current.Ui;
            ui.ChatWidth = ChatPanel.Width;
            ui.ChatHeight = ChatPanel.Height;

            try
            {
                AgentsStore.Save(AgentsStore.Current);
            }
            catch (Exception ex)
            {
                AppLog.Error("保存聊天框尺寸失败", ex);
            }
        }

        public void ReloadCharacter()
        {
            ImageCache.Clear();
            BuildImages();
            SetState(PetState.Idle);
        }

        private void ApplyWindowSize()
        {
            Root.Width = LayoutWidth;
            Root.Height = LayoutHeight;
            RootScale.ScaleX = 1;
            RootScale.ScaleY = 1;
            Width = ScaledWindowWidth;
            Height = ScaledWindowHeight;
        }

        private void PositionBubble()
        {
            Bubble.HorizontalAlignment = Pet.HorizontalAlignment;
            Bubble.VerticalAlignment = Pet.VerticalAlignment;
            double gap = ScaledPetSize + 6;
            Bubble.Margin = new Thickness(0, _panelBelow ? gap : 0, 0, _panelBelow ? 0 : gap);
        }

        private void ShowReplyBubble(string text)
        {
            // 面板展开时内容已经在面板里，再弹气泡会重复一份
            if (_expanded)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(text) || !AgentsStore.Current.Ui.BubbleEnabled)
            {
                return;
            }

            var trimmed = text.Trim();
            const int max = 88;
            if (trimmed.Length > max)
            {
                trimmed = "…" + trimmed.Substring(trimmed.Length - max);
            }

            BubbleText.Text = trimmed;
            Bubble.Visibility = Visibility.Visible;
            _anchorValid = false;
            ApplyLayout(false);
            Bounce(BubbleScale);

            if (_bubbleTimer == null)
            {
                _bubbleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
                _bubbleTimer.Tick += (s, e) =>
                {
                    _bubbleTimer.Stop();
                    HideBubble();
                    ApplyLayout(true);
                };
            }

            _bubbleTimer.Stop();
            _bubbleTimer.Interval = TimeSpan.FromSeconds(9);
            _bubbleTimer.Start();
        }

        /// <summary>简短状态气泡，复用同一个回复气泡与计时器；不显示在展开的聊天窗口之上。</summary>
        private void ShowStatusBubble(string text, int autoHideMs = 2600)
        {
            if (_expanded || string.IsNullOrWhiteSpace(text) || !AgentsStore.Current.Ui.BubbleEnabled)
            {
                return;
            }

            var trimmed = text.Trim();
            if (trimmed.Length > 88) trimmed = trimmed.Substring(0, 87) + "…";
            BubbleText.Text = trimmed;
            Bubble.Visibility = Visibility.Visible;
            _anchorValid = false;
            ApplyLayout(false);
            Bounce(BubbleScale);

            if (_bubbleTimer == null)
            {
                _bubbleTimer = new DispatcherTimer();
                _bubbleTimer.Tick += (s, e) =>
                {
                    _bubbleTimer.Stop();
                    HideBubble();
                    ApplyLayout(true);
                };
            }

            _bubbleTimer.Stop();
            _bubbleTimer.Interval = TimeSpan.FromMilliseconds(autoHideMs);
            _bubbleTimer.Start();
        }

        private void HideBubble()
        {
            Bubble.Visibility = Visibility.Collapsed;
            _bubbleTimer?.Stop();
        }

        private static void Bounce(ScaleTransform scale)
        {
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.42 };
            var duration = TimeSpan.FromMilliseconds(280);
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, duration) { EasingFunction = ease, From = 0.88 });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1, duration) { EasingFunction = ease, From = 0.88 });
        }

        private void OnBubbleClick(object sender, MouseButtonEventArgs e)
        {
            HideBubble();
            if (!_expanded)
            {
                TogglePanel();
            }

            e.Handled = true;
        }

        private bool MoveWindowTo(double leftDip, double topDip)
        {
            if (double.IsNaN(leftDip) || double.IsNaN(topDip)
                || double.IsInfinity(leftDip) || double.IsInfinity(topDip))
            {
                return false;
            }

            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            var scale = GetDipScale();
            var origin = new POINT();
            if (!ClientToScreen(_owner, ref origin)) return false;
            var x = (int)Math.Round(leftDip / scale) - origin.X;
            var y = (int)Math.Round(topDip / scale) - origin.Y;

            if (IsIconic(_owner) || (x == _lastWindowX && y == _lastWindowY)) return false;
            if (_dragging) MarkDragFootprint();
            if (!SetWindowPos(
                handle,
                IntPtr.Zero,
                x,
                y,
                0,
                0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoCopyBits)) return false;
            _lastWindowX = x;
            _lastWindowY = y;

            if (_dragging) MarkDragFootprint();
            PauseAnimWhileMoving();
            return true;
        }

        private void PauseAnimWhileMoving()
        {
            if (!BluePetAnimator.IsDynamic)
            {
                _animator.SetPaused(false);
                return;
            }

            _animator.SetPaused(true);

            if (_animResume == null)
            {
                _animResume = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                _animResume.Tick += (s, e) =>
                {
                    _animResume.Stop();
                    if (!_dragging)
                    {
                        _animator.SetPaused(false);
                    }
                };
            }

            _animResume.Stop();
            _animResume.Start();
        }

        #endregion

        #region 位置记忆

        private bool LoadPosition()
        {
            try
            {
                if (!File.Exists(AppPaths.PetPosFile))
                {
                    return false;
                }

                var parts = File.ReadAllText(AppPaths.PetPosFile).Trim().Split(',');
                if (parts.Length != 2)
                {
                    return false;
                }

                double x;
                double y;
                if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                    || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                {
                    return false;
                }

                var left = SystemParameters.VirtualScreenLeft;
                var top = SystemParameters.VirtualScreenTop;
                var right = left + SystemParameters.VirtualScreenWidth;
                var bottom = top + SystemParameters.VirtualScreenHeight;

                if (x < left - PetSize || x > right || y < top - PetSize || y > bottom)
                {
                    return false;
                }

                _petLeft = x;
                _petTop = y;
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("读取位置失败", ex);
                return false;
            }
        }

        private void SavePosition()
        {
            try
            {
                AppPaths.Ensure();
                var text = _petLeft.ToString("0.##", CultureInfo.InvariantCulture)
                           + "," + _petTop.ToString("0.##", CultureInfo.InvariantCulture);
                File.WriteAllText(AppPaths.PetPosFile, text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                AppLog.Error("保存位置失败", ex);
            }
        }

        #endregion

        #region 交互

        private Action _dragOrigin;
        private bool _dragDirty;
        private int _dragDirtyLeft, _dragDirtyTop, _dragDirtyRight, _dragDirtyBottom;

        /// <summary>
        /// Remember every exposed rectangle while dragging. Invalidating only
        /// the drag start and the last pre-snap rect leaves the rectangles in
        /// between behind as a translucent "ghost" trail.
        /// </summary>
        private void MarkDragFootprint()
        {
            int left, top, right, bottom;
            if (!EmbeddedChild.TryFootprint(this, _owner, out left, out top, out right, out bottom)) return;
            if (!_dragDirty)
            {
                _dragDirty = true;
                _dragDirtyLeft = left;
                _dragDirtyTop = top;
                _dragDirtyRight = right;
                _dragDirtyBottom = bottom;
                return;
            }

            if (left < _dragDirtyLeft) _dragDirtyLeft = left;
            if (top < _dragDirtyTop) _dragDirtyTop = top;
            if (right > _dragDirtyRight) _dragDirtyRight = right;
            if (bottom > _dragDirtyBottom) _dragDirtyBottom = bottom;
        }

        private Action DragRepaint()
        {
            if (!_dragDirty) return null;
            var left = _dragDirtyLeft;
            var top = _dragDirtyTop;
            var right = _dragDirtyRight;
            var bottom = _dragDirtyBottom;
            _dragDirty = false;
            return () => EmbeddedChild.RedrawRect(_owner, left, top, right, bottom);
        }

        private void RefreshSurface(Action previous)
        {
            Root.InvalidateVisual();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible) return;
                previous?.Invoke();
                EmbeddedChild.RepaintFootprint(this, _owner)?.Invoke();
            }), DispatcherPriority.Loaded);
        }

        private void OnPetDown(object sender, MouseButtonEventArgs e)
        {
            TouchActivity();
            _downClickCount = e.ClickCount;
            PetScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PetScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            if (Bubble.Visibility == Visibility.Visible) { HideBubble(); ApplyLayout(true); }

            _dragStartScreen = MouseMessagePosition();
            _dragStartLeft = _petLeft;
            _dragStartTop = _petTop;
            _moved = false;
            _dragDirty = false;
            MarkDragFootprint();
            _dragOrigin = EmbeddedChild.RepaintFootprint(this, _owner);
            _dragging = true;
            _animResume?.Stop();
            _turnShowTimer?.Stop();
            _turnRepaintTimer?.Stop();
            _animator.SetPaused(true);
            if (!TryTiaClientDip(out _dragArea))
            {
                _dragArea = TiaClientDip();
            }

            Pet.CaptureMouse();
            e.Handled = true;
        }

        private void OnPetMove(object sender, MouseEventArgs e)
        {
            if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            UpdatePetDrag(MouseMessagePosition());
        }

        private void UpdatePetDrag(POINT current)
        {
            var scale = GetDipScale();
            var dx = (current.X - _dragStartScreen.X) * scale;
            var dy = (current.Y - _dragStartScreen.Y) * scale;

            if (!_moved && (Math.Abs(dx) > 3 || Math.Abs(dy) > 3))
            {
                _moved = true;
            }

            if (!_moved)
            {
                return;
            }

            _petLeft = _dragStartLeft + dx;
            _petTop = _dragStartTop + dy;

            ClampToArea(_dragArea, true, false);
        }

        private void OnPetUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            // Fast drags can coalesce all intermediate move events.
            UpdatePetDrag(MouseMessagePosition());
            var click = !_moved;
            FinishDrag();
            if (click)
            {
                if (_downClickCount >= 2) PerformDoubleClick();
                else PerformSingleClick();
            }
        }

        private void FinishDrag()
        {
            _dragging = false;
            if (Pet.IsMouseCaptured) Pet.ReleaseMouseCapture();
            var origin = _dragOrigin;
            _dragOrigin = null;
            if (!_moved) { _dragDirty = false; _animator.SetPaused(false); return; }
            var beforeFlip = EmbeddedChild.RepaintFootprint(this, _owner);
            MarkDragFootprint();
            _moved = false;
            var oldPanelRight = _panelRight;
            var oldPanelBelow = _panelBelow;
            var oldFlipped = _flipped;
            SnapToEdges();
            _anchorValid = false;
            ApplyLayout(false);
            UpdateFlip();
            var turned = oldPanelRight != _panelRight || oldPanelBelow != _panelBelow || oldFlipped != _flipped;
            MarkDragFootprint();
            var dirty = DragRepaint();
            Action repaint = () =>
            {
                if (origin != null) origin();
                if (beforeFlip != null) beforeFlip();
                if (dirty != null) dirty();
            };
            // A side flip moves the whole layered window at once, whether the
            // chat panel is open or not. Skip the long old-rectangle repaint
            // on that path: hide the stale surface for one WPF render, then
            // show + paint only new.
            // Same delayed hide/show + repaint path for every turn, whether
            // the chat panel is open or closed (user accepted the short
            // disappearance to trade for no residual snapshot).
            if (turned) ResurfaceAfterTurn(dirty);
            else RefreshSurface(repaint);
            // Resuming via the 180ms settle timer leaves the previous layered
            // window snapshot at the old position until the next frame ticks.
            // Resume and show a frame synchronously instead: the new surface
            // makes DWM drop the old-position snapshot immediately.
            _animResume?.Stop();
            if (BluePetAnimator.IsDynamic)
            {
                _animator.SetPaused(false);
                _animator.Play(BluePetSkinState(_petState));
            }
            SavePosition();
        }

        /// <summary>
        /// Turning/side switching moves the whole layered child at once. The
        /// old DWM snapshot can stay for a frame; hide it for one WPF render
        /// and show it at the new geometry so there is no old-position copy.
        /// </summary>
        private void ResurfaceAfterTurn(Action oldRepaint)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            ShowWindow(hwnd, 0); // SW_HIDE
            EmbeddedChild.FlushComposition();
            // One union redraw (covers all old drag footprints + the new
            // window) while hidden. Doing it here, not after showing, avoids
            // any brief old-pixel band; one call keeps the hidden gap short.
            oldRepaint?.Invoke();

            // Give WPF and TIA a fixed window to finish their late paints
            // instead of racing the dispatcher priority. While hidden, a
            // 70ms settle removes the probabilistic stale-frame result; after
            // showing, two short follow-up repaints catch any late parent paint.
            _turnShowTimer?.Stop();
            _turnRepaintTimer?.Stop();
            var showTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            _turnShowTimer = showTimer;
            showTimer.Tick += (s, e) =>
            {
                showTimer.Stop();
                if (!IsWindow(hwnd)) return;
                ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
                Root.InvalidateVisual();
                EmbeddedChild.RepaintFootprint(this, _owner)?.Invoke();
                if (BluePetAnimator.IsDynamic) _animator.Play(BluePetSkinState(_petState));
                else PetImage.InvalidateVisual();

                var repaintTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                _turnRepaintTimer = repaintTimer;
                var extraRepaints = 2;
                repaintTimer.Tick += (s2, e2) =>
                {
                    if (!IsWindow(hwnd)) { repaintTimer.Stop(); return; }
                    Root.InvalidateVisual();
                    EmbeddedChild.RepaintFootprint(this, _owner)?.Invoke();
                    PetImage.InvalidateVisual();
                    if (--extraRepaints <= 0) repaintTimer.Stop();
                };
                repaintTimer.Start();
            };
            showTimer.Start();
        }

        private void OnPetLostCapture(object sender, MouseEventArgs e)
        {
            if (_dragging) FinishDrag();
        }

        private static SoundPlayer _clickPlayer;

        private static void PlayClickSound()
        {
            try
            {
                var sound = AgentsStore.Current.Ui.ClickSound;
                if (!string.IsNullOrWhiteSpace(sound) && sound != "default")
                {
                    var path = Path.Combine(AppPaths.SoundsDir, sound + ".wav");
                    if (File.Exists(path))
                    {
                        using (var player = new SoundPlayer(path))
                        {
                            player.Play();
                        }

                        return;
                    }
                }

                if (File.Exists(AppPaths.ClickSoundFile))
                {
                    using (var player = new SoundPlayer(AppPaths.ClickSoundFile))
                    {
                        player.Play();
                    }

                    return;
                }

                if (_clickPlayer == null)
                {
                    var resource = Application.GetResourceStream(
                        new Uri("pack://application:,,,/TiaAssistant.PetHost;component/Assets/click.wav", UriKind.Absolute));
                    if (resource == null)
                    {
                        return;
                    }

                    _clickPlayer = new SoundPlayer(resource.Stream);
                    _clickPlayer.Load();
                }

                _clickPlayer.Play();
            }
            catch
            {
            }
        }

        private void BouncePet()
        {
            var ease = new ElasticEase
            {
                EasingMode = EasingMode.EaseOut,
                Oscillations = 2,
                Springiness = 6
            };

            var duration = TimeSpan.FromMilliseconds(520);
            const double from = 0.84;

            PetScaleTransform.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1, duration) { EasingFunction = ease, From = from });
            PetScaleTransform.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1, duration) { EasingFunction = ease, From = from });
        }

        public void PreviewPetScale(double scale)
        {
            _petScale = scale < 0.6 ? 0.6 : (scale > 2.0 ? 2.0 : scale);
            PetScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            PetScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            PetScaleTransform.ScaleX = 1;
            PetScaleTransform.ScaleY = 1;

            Pet.Width = ScaledPetSize;
            Pet.Height = ScaledPetSize;
            PetImage.Width = ScaledPetSize;
            PetImage.Height = ScaledPetSize;

            ApplyWindowSize();
            ApplyLayout(false);
        }

        public void PreviewChatSize(double width, double height)
        {
            if (width < 220) width = 220;
            if (width > 820) width = 820;
            if (height < 200) height = 200;
            if (height > 640) height = 640;

            ChatPanel.Width = Math.Max(292,width);
            ChatPanel.Height = Math.Max(228,height);
            ApplyWindowSize();
            ApplyLayout(true);
        }

        public void PreviewChatScale(double scale)
        {
            if (scale < 0.6) scale = 0.6;
            if (scale > 2.0) scale = 2.0;

            ChatPanel.Width = Math.Max(292, Math.Min(820, 396 * scale));
            ChatPanel.Height = Math.Max(228, Math.Min(640, 248 * scale));
            ApplyWindowSize();
            ApplyLayout(true);
        }

        private void SnapToEdges()
        {
            if (!AgentsStore.Current.Ui.SnapEnabled)
            {
                return;
            }

            var area = TiaClientDip();
            const double threshold = 24;
            var maxLeft = area.Right - ScaledPetSize;
            var maxTop = area.Bottom - ScaledPetSize;

            if (_petLeft - area.Left < threshold)
            {
                _petLeft = area.Left;
            }
            else if (maxLeft - _petLeft < threshold)
            {
                _petLeft = maxLeft;
            }

            if (_petTop - area.Top < threshold)
            {
                _petTop = area.Top;
            }
            else if (maxTop - _petTop < threshold)
            {
                _petTop = maxTop;
            }
        }

        private void TogglePanel()
        {
            if (_reviewResult != null) { CompleteReview(false); return; }
            _expanded = !_expanded;
            HideBubble();
            int revision = ++_panelRevision;
            var scale = ChatPanel.RenderTransform as ScaleTransform;
            if (scale == null)
            {
                scale = new ScaleTransform(0.96, 0.96);
                ChatPanel.RenderTransform = scale;
            }
            if (_expanded)
            {
                _anchorValid = false;
                ApplyLayout(true);
                if (ChatPanel.Visibility != Visibility.Visible) ChatPanel.Opacity = 0;
                ChatPanel.Visibility = Visibility.Visible;
            }
            ChatPanel.IsHitTestVisible = _expanded;
            ChatPanel.RenderTransformOrigin = new Point(_panelRight ? 0 : 1, _panelBelow ? 0 : 1);
            var duration = TimeSpan.FromMilliseconds(_expanded ? 155 : 105);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(ChatPanel.Opacity, _expanded ? 1 : 0, duration) { EasingFunction = ease };
            if (!_expanded)
            {
                Keyboard.ClearFocus();
                fade.Completed += (s, e) =>
                {
                    if (_panelRevision == revision && !_expanded) ChatPanel.Visibility = Visibility.Hidden;
                };
            }
            var zoom = new DoubleAnimation(scale.ScaleX, _expanded ? 1 : 0.96, duration) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            ChatPanel.BeginAnimation(OpacityProperty, fade);
            TailSmall.BeginAnimation(OpacityProperty, fade);
            TailLarge.BeginAnimation(OpacityProperty, fade);
            if (_expanded) Input.Focus();
        }

        private int _panelRevision;

        public void OpenPanel()
        {
            if (_expanded)
            {
                return;
            }

            TogglePanel();
        }

        private void OnMenuOpen(object sender, RoutedEventArgs e)
        {
            RefreshSelection();
            if (!_expanded)
            {
                TogglePanel();
            }
        }

        private void OnHide(object sender, RoutedEventArgs e)
        {
            if (_expanded)
            {
                TogglePanel();
            }
        }

        private void OnMenuExit(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        public void RefreshSelection()
        {
            var info = _selection;
            var label = info == null ? null : info.Label;
            var type = info == null ? null : info.Type;

            if (string.IsNullOrWhiteSpace(label))
            {
                SelectionText.Text = "未选中对象";
                return;
            }

            SelectionText.Text = string.IsNullOrWhiteSpace(type) ? label : label + " · " + type;
        }

        private readonly ProjectSession _session = new ProjectSession();

        public void ApplySelection(SelectionInfo info)
        {
            _selection = info ?? SelectionInfo.Empty;
            if (_session.Select(_selection.ProjectKey, _selection.Project))
            {
                CompleteReview(false);
                _history.Clear();
                _localChoices.Clear();
                _lastReadOperation = null;
                _lastReadData = null;
                _pendingMemoryCandidate = null;
                Messages.Children.Clear();
                _messageSize = 0;
                _lastMessage = null;
                _lastRawMessage = null;
                BubbleText.Text = "";
                Bubble.Visibility = Visibility.Collapsed;
                StatusText.Text = "工程上下文已更新";
            }
            RefreshSelection();
        }

        public void ShowPet()
        {
            if (!IsVisible)
            {
                Show();
            }

            EmbeddedChild.Raise((Window)_settings ?? this);
        }

        public void ShowResult(string text)
        {
            if (!_expanded)
            {
                TogglePanel();
            }

            if (!IsVisible)
            {
                Show();
            }

            Append(text);
            StatusText.Text = "就绪";
        }

        #endregion

        #region AI

        private void ApplyAgentName()
        {
            var active = AgentsStore.Active;
            AgentName.Text = active == null ? "博途学习助手" : active.DisplayName;
            ModeButton.Content = active?.Ready != true ? "本机" : !active.AllowsProject ? "本机查阅"
                : active.AllowsWrites ? "写入需确认" : "只读助手";
            ModeButton.ToolTip = active?.Ready != true ? "尚未配置模型。点击设置。"
                : !active.AllowsProject ? "模型无法读取工程。可用 /查块 关键词 本机查找。点击查看权限。"
                : active.AllowsWrites ? "模型可调用工程工具，每次写入仍需本机审批。点击查看权限。"
                : "模型可读取工程和编译，不能写入。点击查看权限。";
        }

        private void OnSettings(object sender, RoutedEventArgs e)
        {
            ShowSettings();
        }

        private SettingsWindow _settings;
        internal void ShowSettings()
        {
            if (_reviewResult != null) return;
            if (_settings != null) { EmbeddedChild.Raise(_settings); return; }
            var previousModel = AgentsStore.Active?.Clone();
            var window = new SettingsWindow { PetHost = this };
            window.Closed += (s, e) =>
            {
                _settings = null;
                IsEnabled = true;
                if (!window.Saved) return;
                if (AgentConfig.SessionChanged(previousModel, AgentsStore.Active))
                {
                    _session.Renew();
                    _localChoices.Clear();
                    _lastReadOperation = null;
                    _lastReadData = null;
                    CompleteReview(false);
                    _history.Clear();
                    _historyScope = null;
                    Bubble.Visibility = Visibility.Collapsed;
                    BubbleText.Text = "";
                    Append("模型设置已更新，后续对话不再附带之前的聊天记录。");
                }
                ApplyAgentName();
                ReloadCharacter();
                ApplyUiSettings();
                ApplyLayout(true);
                StatusText.Text = "配置已保存";
            };
            try
            {
                EmbeddedChild.Attach(window, _owner);
                _settings = window;
                IsEnabled = false;
                window.Show();
                EmbeddedChild.Check(window, _owner);
                EmbeddedChild.Center(window, _owner);
            }
            catch (Exception ex)
            {
                window.Close();
                AppLog.Error("设置页内嵌失败", ex);
            }
        }

        private async void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0
                && (Keyboard.Modifiers & ModifierKeys.Alt) == 0)
            {
                if (TryAttachClipboardImage())
                {
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                await SendAsync();
            }
        }

        /// <summary>Ctrl+V 或右键粘贴时，把剪贴板里的截图变成待发送的图片，不走普通文本粘贴。</summary>
        private void OnInputPasting(object sender, DataObjectPastingEventArgs e)
        {
            if (TryAttachClipboardImage()) e.CancelCommand();
        }

        private bool TryAttachClipboardImage()
        {
            try
            {
                if (!VisionClient.ShouldAttachClipboardImage(Clipboard.ContainsImage(), Clipboard.ContainsText())) return false;
                if (_busy)
                {
                    StatusText.Text = "正在处理上一轮，完成后再粘贴图片";
                    return true;
                }

                string source, error;
                var png = VisionClient.Capture(new VisionRequest(), out source, out error);
                if (png == null)
                {
                    Append("[图片] " + (error ?? "无法读取剪贴板图片。"));
                    StatusText.Text = "图片无法读取";
                    return true;
                }

                _pendingImage = png;
                _pendingImageSource = source;
                PasteHintText.Text = "已粘贴图片，发送即可识图（" + Math.Max(1, (png.Length + 1023) / 1024) + " KB）";
                PasteBanner.Visibility = Visibility.Visible;
                StatusText.Text = "已粘贴图片，等待发送";
                Input.Focus();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void RemovePendingImage(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            ClearPendingImage();
            StatusText.Text = "已移除图片";
            Input.Focus();
        }

        private void ClearPendingImage()
        {
            _pendingImage = null;
            _pendingImageSource = null;
            PasteBanner.Visibility = Visibility.Collapsed;
        }

        private async void OnSend(object sender, RoutedEventArgs e)
        {
            await SendAsync();
        }

        private bool _recheckProject;
        private string _pendingMemoryCandidate;
        private async Task SendAsync()
        {
            if (_busy || (string.IsNullOrWhiteSpace(Input.Text) && _pendingImage == null)) return;
            if (_pendingImage != null)
            {
                await SendPastedImageAsync();
                return;
            }
            var draft = Input.Text;
            var localAnswer = LocalHelp.Answer(draft);
            if (string.IsNullOrEmpty(localAnswer)) localAnswer = LocalHelp.AnswerIdentity(draft, AgentsStore.Active);
            if (!string.IsNullOrEmpty(localAnswer))
            {
                Input.Clear();
                Append(localAnswer);
                StatusText.Text = "本机帮助";
                return;
            }
            if (PreferenceMemory.Handles(draft))
            {
                try
                {
                    if (PreferenceMemory.IsConfirmOnly(draft))
                    {
                        if (string.IsNullOrWhiteSpace(_pendingMemoryCandidate))
                        {
                            Append("没有待确认的候选记忆。直接保存请用：/记住 内容");
                            return;
                        }
                        var saved = PreferenceMemory.Execute(AppPaths.Dir, "/记住 " + _pendingMemoryCandidate);
                        _pendingMemoryCandidate = null;
                        Input.Clear();
                        Append(saved);
                    }
                    else if (PreferenceMemory.IsIgnore(draft))
                    {
                        _pendingMemoryCandidate = null;
                        Input.Clear();
                        Append("已忽略这条候选记忆。");
                    }
                    else
                    {
                        var result = PreferenceMemory.Execute(AppPaths.Dir, draft);
                        _pendingMemoryCandidate = null;
                        Input.Clear();
                        Append(result);
                    }
                    StatusText.Text = "本机偏好";
                }
                catch (InvalidDataException ex) { Append(ex.Message); }
                catch (Exception) { Append("无法访问本机偏好记忆，输入已保留。"); }
                return;
            }
            if (MemoryPolicy.Handles(draft))
            {
                Input.Clear();
                Append(MemoryPolicy.Execute(draft));
                StatusText.Text = "本机记忆设置";
                return;
            }
            if (CloudRunLog.Handles(draft))
            {
                Input.Clear();
                Append(CloudRunLog.View(AppPaths.LogFile));
                StatusText.Text = "本机云端记录";
                return;
            }
            var inputText = draft.Trim();
            var activeAgent = AgentsStore.Active;
            var hasAgent = activeAgent?.Ready == true && activeAgent.AllowsProject;
            var localQuery = LocalLookup.Query(inputText, hasAgent);
            var localFind = localQuery != null;
            if ((inputText.StartsWith("/查块", StringComparison.Ordinal) || inputText.StartsWith("／查块", StringComparison.Ordinal))
                && (localQuery == null || localQuery.Length > 128))
            {
                Append("请用 /查块 加空格和 1 至 128 个字符，单行输入。草稿已保留，没有发送给模型。");
                return;
            }
            if (localFind && string.IsNullOrWhiteSpace(localQuery))
            {
                Append("输入 /查块 关键词，如 /查块 FC2 或 /查块 PLC_1 电机。只查本机，不发送给模型。");
                return;
            }
            int pickedIndex;
            int? pickedNetwork;
            var selecting = LocalLookup.TryPick(inputText, out pickedIndex, out pickedNetwork)
                && _localChoices.Count != 0;
            var nextNetwork = LocalLookup.FollowNetwork(inputText);
            var following = !hasAgent && _lastReadData != null && nextNetwork.HasValue;
            var needsProject = selecting || following || localFind || ProjectNotes.Handles(draft) || ExperienceCards.Handles(draft) || _recheckProject || _session.Bound
                || ProjectCommandRouter.Parse(inputText) != null;
            // On a fresh session, a free-form question must also be able to discover the open project.
            var discover = !needsProject && hasAgent;
            if (needsProject || discover)
            {
                _busy = true;
                var previous = _session.Token;
                var reconnect = _recheckProject;
                _recheckProject = true;
                StatusText.Text = "核对当前工程…";
                try
                {
                    var result = await TiaBridgeClient.ExecuteAsync("project_identity", null);
                    if (previous.IsCancellationRequested) return;
                    if (discover && result?.Error?.Code == "PROJECT_NOT_OPEN")
                    {
                        _recheckProject = false;
                        if (Input.Text != draft) return;
                        ProjectSession.Expected.Value = null;
                        ProjectSession.Active.Value = _session.Token;
                        _busy = false;
                        await SendInProjectAsync();
                        return;
                    }
                    var key = result?.Data?.ProjectKey;
                    if (result?.Ok != true || string.IsNullOrWhiteSpace(key))
                    {
                        ApplySelection(SelectionInfo.Empty);
                        Append(result?.Error?.Message ?? "无法确定当前工程，请检查博途连接。");
                        StatusText.Text = "工程未确认";
                        return;
                    }
                    _recheckProject = false;
                    if (!_session.IsCurrent(key))
                    {
                        var wasBound = _session.Bound;
                        ApplySelection(new SelectionInfo { Project = result.Data.ProjectName, ProjectKey = key });
                        if (wasBound || reconnect)
                        {
                            Append("工程已切换到 " + result.Data.ProjectName + "，本次未发送。请核对输入后重新发送。");
                            return;
                        }
                    }
                    ProjectSession.Expected.Value = key;
                    StatusText.Text = "就绪";
                    if (Input.Text != draft) return;
                }
                catch (Exception ex)
                {
                    if (!previous.IsCancellationRequested)
                    {
                        ApplySelection(SelectionInfo.Empty);
                        StatusText.Text = "工程核对失败";
                        Append("工程核对失败，本次未发送。" + ex.Message);
                    }
                    return;
                }
                finally { _busy = false; }
            }
            if (selecting || following)
            {
                // Bind follow-up reads only to the last confirmed project and explicit selection.
                if (selecting)
                {
                    var index = pickedIndex;
                    if (index < 1 || index > _localChoices.Count)
                    {
                        Append("请输入上方清单里的序号，或用 /查块 重新查找。");
                        return;
                    }
                    var choice = _localChoices[index - 1];
                    ProjectSession.Active.Value = _session.Token;
                    await ExecuteProjectCommandAsync(inputText, new ProjectCommand {
                        Kind = ProjectCommandKind.ReadBlock, Plc = choice.Plc, Block = choice.Name,
                        Network = pickedNetwork
                    }, true);
                }
                else if (_lastReadData != null)
                {
                    ProjectSession.Active.Value = _session.Token;
                    await ExecuteProjectCommandAsync(inputText, new ProjectCommand {
                        Kind = ProjectCommandKind.ReadBlock, Plc = _lastReadData.Plc, Block = _lastReadData.Block,
                        Network = nextNetwork.Value
                    }, true);
                }
                return;
            }
            _localChoices.Clear();
            if (localFind)
            {
                _lastReadData = null;
                _lastReadOperation = null;
                _busy = true;
                var localToken = _session.Token;
                ProjectSession.Active.Value = localToken;
                try
                {
                    StatusText.Text = "查找程序块…";
                    var response = await TiaBridgeClient.ExecuteAsync("list_blocks", new BridgeRequestData());
                    if (localToken.IsCancellationRequested) return;
                    if (response?.Ok != true || response.Data == null)
                    {
                        Append(response?.Error?.Message ?? "没有收到块清单。");
                        StatusText.Text = "查找未完成";
                        return;
                    }
                    if (Input.Text == draft) Input.Clear();
                    Append("你：" + inputText);
                    var matches = BlockSearch.Describe(response.Data.Text, localQuery, _localChoices);
                    if (_localChoices.Count != 0)
                        matches += Environment.NewLine + "回复序号读取本机程序，也可输入“第1个 第2网络”。";
                    Append(matches);
                    StatusText.Text = "本机查找";
                }
                catch (Exception) { if (!localToken.IsCancellationRequested) Append("本机查找失败，请检查博途连接。"); }
                finally { _busy = false; }
                return;
            }
            if (ProjectNotes.Handles(draft))
            {
                try
                {
                    var note = ProjectNotes.Execute(AppPaths.Dir, ProjectSession.Expected.Value, draft);
                    Input.Clear();
                    Append(note);
                    StatusText.Text = "本机笔记";
                }
                catch (InvalidDataException ex) { Append(ex.Message); }
                catch (Exception) { Append("无法访问本机工程笔记，输入已保留。"); }
                return;
            }
            if (ExperienceCards.Handles(draft))
            {
                Input.Clear();
                Append(ExperienceCards.View(AppPaths.Dir, ProjectSession.Expected.Value));
                StatusText.Text = "本机经验卡";
                return;
            }
            ProjectSession.Active.Value = _session.Token;
            await SendInProjectAsync();
        }

        /// <summary>已粘贴的截图：把输入框里的文字当作问题（可空），直接走视觉模型。</summary>
        private async Task SendPastedImageAsync()
        {
            if (_busy || _pendingImage == null) return;
            var agent = AgentsStore.Active;
            if (agent == null || !agent.Ready)
            {
                Append("还没配置模型。点右上角「设置」，填好 BaseUrl / ApiKey / Model 再发。");
                SetState(PetState.Oops);
                ScheduleIdle(1600);
                return;
            }

            var text = (Input.Text ?? string.Empty).Trim();
            if (text == "/识图" || text == "／识图" || text == "识图" || text == "识别图片") text = string.Empty;
            var image = _pendingImage;
            var source = _pendingImageSource ?? "剪贴板图片";
            ClearPendingImage();
            Input.Clear();
            Append("你：" + (text.Length == 0 ? "[粘贴的图片] " + source : text));
            Append("图片：" + source + "（将发送给视觉模型，仅识别，不改工程）");
            _busy = true;
            SetState(PetState.Thinking);
            ShowStatusBubble("正在识图…");
            StatusText.Text = "识图中…";
            var parentSession = ProjectSession.Active.Value;
            _chatStop = CancellationTokenSource.CreateLinkedTokenSource(parentSession);
            ProjectSession.Active.Value = _chatStop.Token;
            _stopRequested = false;
            SendTask.Visibility = Visibility.Collapsed;
            StopTask.IsEnabled = true;
            StopTask.Visibility = Visibility.Visible;

            try
            {
                var visionReply = await VisionClient.AskAsync(agent, image, text, _chatStop.Token);
                ProjectSession.Active.Value.ThrowIfCancellationRequested();
                Append(agent.DisplayName + "：" + visionReply);
                _history.Add(new ChatTurn("user", text.Length == 0 ? "/识图" : text));
                _history.Add(new ChatTurn("assistant", visionReply));
                TrimHistory();
                SetState(PetState.Explaining);
                StatusText.Text = "就绪";
                ShowReplyBubble(visionReply);
                ScheduleIdle(1200);
            }
            catch (Exception ex)
            {
                if (_stopRequested && !parentSession.IsCancellationRequested)
                {
                    Append("本轮已停止。已读取的结果不会被改动。");
                    SetState(PetState.Idle);
                    StatusText.Text = "已停止";
                    return;
                }
                if (ProjectSession.Active.Value.IsCancellationRequested) { StatusText.Text = "会话已更新，请核对之前的操作结果"; return; }
                AppLog.Error("粘贴识图失败", ex);
                Append("[出错] " + ex.Message);
                ShowReplyBubble("[出错] " + ex.Message);
                SetState(PetState.Oops);
                ScheduleIdle(2000);
                StatusText.Text = "出错";
            }
            finally
            {
                ProjectSession.Active.Value = parentSession;
                StopTask.Visibility = Visibility.Collapsed;
                SendTask.Visibility = Visibility.Visible;
                _chatStop.Dispose();
                _chatStop = null;
                _stopRequested = false;
                _busy = false;
                AppendText(Environment.NewLine);
            }
        }

        private async Task SendInProjectAsync()
        {
            if (_busy)
            {
                return;
            }

            var text = Input.Text == null ? null : Input.Text.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var agent = AgentsStore.Active;
            var useToolChat = agent != null && agent.Ready && agent.AllowsProject && _session.Bound;
            if (!useToolChat)
            {
                var command = ProjectCommandRouter.Parse(text);
                if (command != null && (command.Kind == ProjectCommandKind.CreateBlock ||
                    command.Kind == ProjectCommandKind.EditBlock) && TurnPolicy.ForbidWrite(text))
                {
                    Append("已按本轮只读要求阻止修改。可以指定块名进行本机读取。");
                    StatusText.Text = "本轮只读";
                    return;
                }
                if (command != null)
                {
                    await ExecuteProjectCommandAsync(text, command);
                    return;
                }
            }

            if (agent == null || !agent.Ready)
            {
                Append("还没配置模型。点右上角「设置」，填好 BaseUrl / ApiKey / Model 再发。");
                SetState(PetState.Oops);
                ScheduleIdle(1600);
                return;
            }

            if (_session.Bound && !agent.AllowsProject
                && ProjectCommandRouter.LooksLikeProjectReadRequest(text))
            {
                Input.Clear();
                Append("你：" + text);
                const string hint = "当前模型没有开启「接收工程数据」授权，所以它看不到工程内容。"
                    + "\n本机读取命令不需要模型授权：列出程序块 / 读取 Main / 读取当前梯形图 / 分析当前块第 2 个网络。"
                    + "\n要让模型分析工程，请到设置里给当前模型打开「允许此模型接收工程数据」。";
                Append(hint);
                ShowReplyBubble(hint);
                StatusText.Text = "需要开启工程数据授权";
                SetState(PetState.Idle);
                return;
            }

            Input.Clear();
            Append("你：" + text);

            _busy = true;
            SetState(PetState.Thinking);
            ShowStatusBubble("正在思考…");
            StatusText.Text = useToolChat ? "思考中…" : "连接中…";
            var parentSession = ProjectSession.Active.Value;
            _chatStop = CancellationTokenSource.CreateLinkedTokenSource(parentSession);
            ProjectSession.Active.Value = _chatStop.Token;
            _stopRequested = false;
            SendTask.Visibility = Visibility.Collapsed;
            StopTask.IsEnabled = true;
            StopTask.Visibility = Visibility.Visible;

            try
            {
                VisionRequest visionRequest;
                if (VisionClient.TryParse(text, out visionRequest))
                {
                    string visionError;
                    var image = VisionClient.Capture(visionRequest, out var imageSource, out visionError);
                    if (image == null) throw new InvalidOperationException(visionError ?? "无法读取图片。");
                    Append("图片：" + imageSource + "（将发送给视觉模型，仅识别，不改工程）");
                    StatusText.Text = "识图中…";
                    var visionReply = await VisionClient.AskAsync(agent, image, visionRequest.Question, _chatStop.Token);
                    ProjectSession.Active.Value.ThrowIfCancellationRequested();
                    Append(agent.DisplayName + "：" + visionReply);
                    _history.Add(new ChatTurn("user", text));
                    _history.Add(new ChatTurn("assistant", visionReply));
                    TrimHistory();
                    SetState(PetState.Explaining);
                    StatusText.Text = "就绪";
                    ShowReplyBubble(visionReply);
                    ScheduleIdle(1200);
                }
                else if (useToolChat)
                {
                    // With project-data consent, the model owns the intent
                    // decision. It can read via tools instead of relying on
                    // exact command phrases; writes remain gated by consent
                    // and per-change approval.
                    var toolReply = await SendToolChatAsync(agent, text);
                    ProjectSession.Active.Value.ThrowIfCancellationRequested();
                    ShowReplyBubble(toolReply);
                }
                else
                {
                    var reply = await StreamAssistantAsync(agent, text, agent.AllowsProject ? SafeContext() : null);
                    ProjectSession.Active.Value.ThrowIfCancellationRequested();
                    SetState(PetState.Explaining);
                    ShowReplyBubble(reply);
                    ScheduleIdle(1200);
                    StatusText.Text = "就绪";
                }
            }
            catch (Exception ex)
            {
                if (_stopRequested && !parentSession.IsCancellationRequested)
                {
                    Append("本轮已停止。之前已提交的操作不会撤销，请以博途回执为准。");
                    SetState(PetState.Idle);
                    StatusText.Text = "已停止";
                    return;
                }
                if (ProjectSession.Active.Value.IsCancellationRequested) { StatusText.Text = "会话已更新，请核对之前的操作结果"; return; }
                AppLog.Error("对话失败", ex);
                Append("[出错] " + ex.Message);
                ShowReplyBubble("[出错] " + ex.Message);
                SetState(PetState.Oops);
                ScheduleIdle(2000);
                StatusText.Text = "出错";
            }
            finally
            {
                ProjectSession.Active.Value = parentSession;
                StopTask.Visibility = Visibility.Collapsed;
                SendTask.Visibility = Visibility.Visible;
                _chatStop.Dispose();
                _chatStop = null;
                _stopRequested = false;
                _busy = false;
                AppendText(Environment.NewLine);
            }
        }

        private async Task<string> SendToolChatAsync(AgentConfig agent, string text)
        {
            var session = ProjectSession.Active.Value;
            session.ThrowIfCancellationRequested();
            if (_historyScope != agent.HistoryScope)
            {
                _history.Clear();
                _historyScope = agent.HistoryScope;
            }
            var history = _history.ToList();
            _pendingMemoryCandidate = null;
            var cards = KnowledgeCards.Match(text);
            // Restrict a copy. Keep the active account and its history scope unchanged.
            agent = agent.Clone();
            var skillId = AgentSkills.MatchSkill(text);
            var skillReadOnly = skillId != null && AgentSkills.IsReadOnly(skillId);
            if (agent.AllowsWrites && (TurnPolicy.ForbidWrite(text) || skillReadOnly))
            {
                agent.SetWriteConsent(false);
                Append(skillId != null
                    ? AgentSkills.Title(skillId) + "技能已加载：本轮只读，已关闭修改工具。"
                    : "本轮只读，已关闭修改工具。");
            }
            else if (skillId != null)
            {
                Append(AgentSkills.Title(skillId) + "技能已加载：写入仍需本机确认。");
            }
            // Resolve the active editor context before building the tool-loop
            // prompt. Both block and network come from one UIA snapshot; when
            // the network is unknown it is written as "未知" (never guessed).
            ActiveContext activeContext = null;
            // Simple concept Q&A that never mentions the open editor pays no
            // ~12 s UIA wait. Complex project turns and "当前/这个块/这段…"
            // references still auto-resolve and inject the editor context.
            if (agent.AllowsProject
                && (AgentPlan.IsComplex(text, skillId) || ActiveContextLogic.HasContextCue(text)))
            {
                if (StatusText != null) StatusText.Text = "识别当前编辑块…";
                activeContext = await ResolveActiveContextAsync();
                session.ThrowIfCancellationRequested();
                if (StatusText != null) StatusText.Text = "思考中…";
            }
            UpdateActiveContextUi(activeContext);
            var prompt = new StringBuilder(BuildAgentPrompt(agent, null, activeContext));
            var knowledge = KnowledgeCards.BuildContext(cards);
            if (!string.IsNullOrWhiteSpace(knowledge))
            {
                prompt.AppendLine().AppendLine(knowledge);
            }
            if (skillId != null)
            {
                var skillBody = AgentSkills.LoadSkill(skillId);
                if (!string.IsNullOrWhiteSpace(skillBody))
                {
                    prompt.AppendLine().AppendLine("[已加载本地技能 " + skillId + " · " + AgentSkills.Title(skillId) + "（与金山云 Skills 中心同一份 SKILL.md）]")
                        .AppendLine(skillBody)
                        .AppendLine(skillReadOnly
                            ? "本轮按该技能只读执行；不得调用任何写工具。"
                            : "按该技能执行；每次写入仍须本机确认，写后必须编译并回读验证。");
                }
            }
            var context = SafeContext();
            if (!string.IsNullOrWhiteSpace(context))
            {
                prompt.AppendLine().AppendLine("[当前选择]").AppendLine(ToolFeedback.Report(context));
            }

            var plan = AgentPlan.Begin(text, agent.AllowsWrites, skillId);
            try
            {
            var progress = new AgentProgress(this, session, plan);
            var receipt = new ToolReceipt();
            var reply = await AgentClient.RunAsync(
                agent,
                prompt.ToString(),
                text,
                AgentTools.ToolsJsonFor(agent),
                (name, arguments) => progress.ExecuteAsync(name, arguments, agent.AllowsWrites),
                8,
                status => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!session.IsCancellationRequested) StatusText.Text = status;
                })),
                receipt,
                (name, result) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (session.IsCancellationRequested) return;
                    StatusText.Text = DescribeToolResult(name, result);
                })),
                history);

            session.ThrowIfCancellationRequested();
            var final = reply ?? string.Empty;
            var citations = KnowledgeCards.CitationText(cards);
            if (!string.IsNullOrEmpty(citations))
            {
                final = final.TrimEnd() + Environment.NewLine + Environment.NewLine + citations;
            }
            Append(agent.DisplayName + "：" + final);
            if (receipt.Confirmed + receipt.Reverted + receipt.Skipped + receipt.Unconfirmed > 0)
            {
                var summary = receipt.Summary();
                Append(summary);
                final = final.TrimEnd() + Environment.NewLine + summary;
            }
            try { ExperienceCards.Record(AppPaths.Dir, ProjectSession.Expected.Value, text, receipt, final); }
            catch (Exception ex) { AppLog.Error("写入本机经验卡失败", ex); }
            var candidate = PreferenceMemory.ExtractCandidate(text);
            if (!string.IsNullOrEmpty(candidate))
            {
                _pendingMemoryCandidate = candidate;
                Append("候选记忆：" + candidate + Environment.NewLine + "输入 /记住 保存，或 /忽略 丢弃。");
            }
            _history.Add(new ChatTurn("user", text));
            _history.Add(new ChatTurn("assistant", final));
            TrimHistory();
            if ((skillId == AgentSkills.EngineeringCheckup || skillId == AgentSkills.QuickCheckup)
                && !string.IsNullOrWhiteSpace(final))
            {
                try
                {
                    var reportPath = ReportExporter.SaveCheckup(AppPaths.Dir, final, DateTime.Now);
                    if (!string.IsNullOrWhiteSpace(reportPath)) Append("报告已保存：" + reportPath);
                }
                catch (Exception ex)
                {
                    AppLog.Error("保存体检报告失败", ex);
                    Append("报告保存失败：" + ex.Message);
                }
            }
            if (receipt.HasIssue || receipt.Uncertain)
            {
                SetState(PetState.Oops);
                StatusText.Text = receipt.Status;
            }
            else if (receipt.Confirmed > 0)
            {
                SetState(PetState.Happy);
                ShowStatusBubble("任务成功！", 3000);
                StatusText.Text = "就绪";
            }
            else
            {
                SetState(PetState.Explaining);
                StatusText.Text = "就绪";
            }
            ScheduleIdle(1200);
            if (plan != null) plan.Complete();
            return final;
            }
            catch
            {
                if (plan != null)
                {
                    if (session.IsCancellationRequested) plan.Cancel(); else plan.Fail();
                }
                throw;
            }
            finally
            {
                ClosePlan();
            }
        }

        private async Task ExecuteProjectCommandAsync(string text, ProjectCommand command, bool localOnly = false)
        {
            if (command.Kind == ProjectCommandKind.EditBlock)
            {
                Input.Clear();
                Append("你：" + text);
                await ExecuteEditAsync(text, command);
                return;
            }

            Input.Clear();
            Append("你：" + text);
            _busy = true;
            SetState(PetState.Working);
            ShowStatusBubble(command.Kind == ProjectCommandKind.CompilePlc ? "正在编译…"
                : command.Kind == ProjectCommandKind.CheckStatus ? "正在检查工程…"
                : command.Kind == ProjectCommandKind.CreateBlock ? "正在新建程序块…"
                : "正在读取工程…");
            StatusText.Text = command.Kind == ProjectCommandKind.CheckStatus
                ? "检查工程连接…"
                : command.Kind == ProjectCommandKind.CompilePlc
                    ? "编译中…"
                    : command.Kind == ProjectCommandKind.CreateBlock
                        ? "新建程序块…"
                        : command.Kind == ProjectCommandKind.ReadActiveLad ? "读取当前梯形图…" : "读取工程中…";

            try
            {
                if (command.Kind == ProjectCommandKind.RetryLastProjectCommand
                    && string.IsNullOrWhiteSpace(_lastReadOperation))
                {
                    Append("博途：还没有可重试的读取命令，请先输入块名或“列出程序块”。");
                    SetState(PetState.Oops);
                    ScheduleIdle(1600);
                    StatusText.Text = "没有可重试命令";
                    return;
                }

                var operation = command.Kind == ProjectCommandKind.RetryLastProjectCommand
                    ? _lastReadOperation
                    : command.Kind == ProjectCommandKind.CheckStatus
                        ? "status"
                        : command.Kind == ProjectCommandKind.ReadActiveLad
                            ? "read_active_lad"
                            : command.Kind == ProjectCommandKind.ListBlocks
                                ? "list_blocks"
                                : command.Kind == ProjectCommandKind.ReadBlock
                                    ? "read_block"
                                    : command.Kind == ProjectCommandKind.CreateBlock ? "create_block" : "compile_plc";
                var data = command.Kind == ProjectCommandKind.RetryLastProjectCommand
                    ? _lastReadData
                    : new BridgeRequestData
                    {
                        Plc = command.Plc,
                        Block = command.Block,
                        Network = command.Network,
                        Template = command.Template,
                        Language = command.Language
                    };
                if (command.Kind == ProjectCommandKind.ReadActiveLad)
                {
                    var activeBlock = await ResolveActiveBlockAsync();
                    if (string.IsNullOrWhiteSpace(activeBlock))
                    {
                        var message = "无法可靠识别当前打开的块，请先输入块名，例如“读取 初始化下行”。";
                        Append("博途：" + message);
                        ShowReplyBubble(message);
                        SetState(PetState.Oops);
                        ScheduleIdle(2000);
                        StatusText.Text = "ACTIVE_BLOCK_UNAVAILABLE";
                        return;
                    }

                    data.Block = activeBlock;
                    // This legacy local path resolves only the block; network is
                    // shown as unknown rather than reusing any stale number.
                    UpdateActiveContextUi(new ActiveContext { Block = activeBlock });
                }

                var response = await TiaBridgeClient.ExecuteAsync(operation, data);
                if (ProjectSession.Active.Value.IsCancellationRequested && ChangeReview.Label(operation) != null
                    && (response?.Data?.Wrote == true || response?.Error?.Code == "WRITE_UNCERTAIN"))
                    Append("原工程有已提交或结果未知的操作，请返回原工程核查，避免重复提交。");
                ProjectSession.Active.Value.ThrowIfCancellationRequested();

                if (response == null || !response.Ok || response.Data == null)
                {
                    if (command.AllowChatFallback
                        && string.Equals(operation, "read_block", StringComparison.OrdinalIgnoreCase)
                        && response != null && response.Error != null
                        && response.Error.Code == "BLOCK_NOT_FOUND")
                    {
                        var chatAgent = AgentsStore.Active;
                        if (chatAgent != null && chatAgent.Ready)
                        {
                            var chatReply = await StreamAssistantAsync(
                                chatAgent, text, chatAgent.AllowsProject ? SafeContext() : null);
                            SetState(PetState.Explaining);
                            ShowReplyBubble(chatReply);
                            ScheduleIdle(1200);
                            StatusText.Text = "就绪";
                            return;
                        }
                    }

                    var error = FormatBridgeError(response == null ? null : response.Error);
                    Append("博途：" + error);
                    ShowReplyBubble(error);
                    var cancelled = response?.Error?.Code == "USER_CANCELLED";
                    SetState(cancelled ? PetState.Idle : PetState.Oops);
                    ScheduleIdle(2000);
                    StatusText.Text = cancelled ? "已取消，未写入" : "操作失败";
                    return;
                }

                if (operation == "read_block" || operation == "read_active_lad")
                {
                    _lastReadOperation = operation;
                    _lastReadData = data;
                }

                if (command.Kind == ProjectCommandKind.ReadBlock
                    || command.Kind == ProjectCommandKind.ReadActiveLad
                    || command.Kind == ProjectCommandKind.RetryLastProjectCommand)
                {
                    if (string.IsNullOrWhiteSpace(response.Data.Context))
                    {
                        Append("博途：没有读取到可分析的内容，请检查块名后重试。");
                        SetState(PetState.Oops);
                        ScheduleIdle(2000);
                        StatusText.Text = "读取结果为空";
                        return;
                    }

                    Append("本地读取结果：" + response.Data.Text);
                    if (!string.IsNullOrWhiteSpace(response.Data.Diagnostic))
                        Append(response.Data.Diagnostic);
                    ShowReplyBubble(response.Data.LocalSummary);

                    var agent = AgentsStore.Active;
                    if (!localOnly && agent != null && agent.Ready && agent.AllowsProject)
                    {
                        try
                        {
                            var reply = await StreamAssistantAsync(
                                agent,
                                text,
                                BuildReadContext(response.Data));
                            ShowReplyBubble(reply);
                        }
                        catch (Exception ex)
                        {
                            if (ProjectSession.Active.Value.IsCancellationRequested) { StatusText.Text = "会话已更新，请核对之前的操作结果"; return; }
                            AppLog.Error("AI 分析失败", ex);
                            Append("AI 分析不可用，以上为直接读取结果。\n[模型错误] " + ex.Message);
                            if (!ProjectSession.Active.Value.IsCancellationRequested) ShowReplyBubble(response.Data.LocalSummary);
                            SetState(PetState.Oops);
                            ScheduleIdle(2000);
                            StatusText.Text = "AI 分析不可用，读取结果已保留";
                            return;
                        }
                    }
                    else
                    {
                        Append(localOnly ? "仅本机读取，未调用模型。" : agent?.Ready == true ? "仅本地检查。可在设置中允许此模型接收工程数据。"
                            : "[未配置模型，以上为直接读取结果]");
                    }
                }
                else
                {
                    var result = response.Data == null ? "操作完成。" : response.Data.Text;
                    Append("博途：" + result);
                    ShowReplyBubble(result);
                }

                if (command.Kind == ProjectCommandKind.CompilePlc)
                {
                    SetState(PetState.Happy);
                    ShowStatusBubble("编译成功！", 3000);
                }
                else if (command.Kind == ProjectCommandKind.CheckStatus || command.Kind == ProjectCommandKind.CreateBlock)
                {
                    SetState(PetState.Happy);
                    ShowStatusBubble("任务成功！", 3000);
                }
                else
                {
                    SetState(PetState.Explaining);
                }
                ScheduleIdle(1200);
                StatusText.Text = response.Data != null && response.Data.Truncated
                    ? "内容已截断，可指定网络继续询问"
                    : response.Data != null && response.Data.Partial
                        ? "部分结构已保留原始 XML"
                        : "就绪";
            }
            catch (Exception ex)
            {
                if (ProjectSession.Active.Value.IsCancellationRequested) { StatusText.Text = "会话已更新，请核对之前的操作结果"; return; }
                AppLog.Error("工程操作失败", ex);
                Append("[工程操作失败] " + ex.Message);
                ShowReplyBubble("[工程操作失败] " + ex.Message);
                SetState(PetState.Oops);
                ScheduleIdle(2000);
                StatusText.Text = "出错";
            }
            finally
            {
                _busy = false;
                AppendText(Environment.NewLine);
            }
        }

        private const string EditPromptRules = @"你是西门子 TIA Portal 的 PLC 工程师。用户要修改工程里某个块。
你只输出 JSON（不是 XML），SimaticML 由程序生成。

JSON 格式：{""ops"":[ ... ]}
可用操作：
1. 追加网络：{""type"":""insert_network"",""after"":<网络号，0=最前，等于现有网络数=末尾>,
   ""network"":{""title"":""..."",""comment"":""..."",""series"":[ 元件... ]}}
   元件写法：
     {""kind"":""contact"",""symbol"":[""DB名"",""成员名""],""negated"":false}
     {""kind"":""coil"",""symbol"":[""DB名"",""成员名""],""coil"":""coil""}      // coil/set/reset
     {""kind"":""parallel"",""parallel"":[ {contact...}, {contact...} ]}          // 并联（用 O 合并）
     {""kind"":""ton"",""instance"":""定时器背景块名"",""pt"":""T#5S""}              // 延时接通，输出接下一元件
2. 改触点常开/常闭：{""type"":""negate"",""networkIndex"":1,""uid"":""25"",""negated"":true}
3. 删除网络：{""type"":""delete_network"",""index"":2}

规则：
- symbol 只能用当前块里真实存在的名字（见下方块结构里的操作数），不要编造。
- UId 从下方块结构里照抄。
- 只输出 JSON，不要代码块、不要解释。

示例（启停自锁）：
{""ops"":[{""type"":""insert_network"",""after"":0,""network"":{""title"":""启停自锁"",""comment"":""启动与自锁并联，停止常闭串联"",""series"":[
  {""kind"":""parallel"",""parallel"":[
     {""kind"":""contact"",""symbol"":[""输入变量"",""1号梯下平层信号""],""negated"":false},
     {""kind"":""contact"",""symbol"":[""输出变量"",""1号梯下行接触器""],""negated"":false}]},
  {""kind"":""contact"",""symbol"":[""输入变量"",""1号梯上平层信号""],""negated"":true},
  {""kind"":""coil"",""symbol"":[""输出变量"",""1号梯下行接触器""],""coil"":""coil""}]}}]}";

        /// <summary>
        /// 真正的 agent 路径：模型自己决定调哪个工具、看结果再决定下一步，程序只执行并回传观察。
        /// </summary>
        private async Task ExecuteEditAsync(string text, ProjectCommand command)
        {
            var receipt = new ToolReceipt();
            AgentPlan plan = null;
            _busy = true;
            SetState(PetState.Thinking);
            ShowStatusBubble("正在思考…");
            StatusText.Text = "思考中…";
            try
            {
                var agent = AgentsStore.Active;
                if (agent == null || !agent.Ready)
                {
                    const string noAgent = "还没有可用的模型，无法执行。";
                    Append(noAgent);
                    ShowReplyBubble(noAgent);
                    SetState(PetState.Oops);
                    ScheduleIdle(1800);
                    StatusText.Text = "未配置模型";
                    return;
                }

                if (!agent.AllowsProject)
                {
                    Append("未向模型发送工程。使用模型编辑前，请在设置中核对此模型的工程数据权限。");
                    StatusText.Text = "仅本地检查";
                    SetState(PetState.Idle);
                    return;
                }
                if (!agent.AllowsWrites)
                {
                    const string readOnly = "当前模型是只读学习模式。需要修改工程时，请在设置里开启「允许此模型修改工程」；现在可以先让它讲解修改思路。";
                    Append(readOnly);
                    ShowReplyBubble(readOnly);
                    StatusText.Text = "只读学习";
                    SetState(PetState.Idle);
                    return;
                }
                var blockHint = command.Block;
                if (string.IsNullOrWhiteSpace(blockHint))
                {
                    blockHint = await ResolveActiveBlockAsync();
                }

                if (string.IsNullOrWhiteSpace(blockHint))
                {
                    blockHint = await MatchBlockFromTextAsync(text);
                }

                if (!string.IsNullOrWhiteSpace(blockHint))
                {
                    Append("（目标块：" + blockHint + "）");
                }

                ProjectSession.Active.Value.ThrowIfCancellationRequested();
                var session = ProjectSession.Active.Value;
                plan = AgentPlan.Begin(text, agent.AllowsWrites);
                var progress = new AgentProgress(this, session, plan);
                var reply = await AgentClient.RunAsync(
                    agent,
                    BuildAgentPrompt(agent, blockHint),
                    text,
                    AgentTools.ToolsJsonFor(agent),
                    (name, arguments) => progress.ExecuteAsync(name, arguments, agent.AllowsWrites),
                    8,
                    status => Dispatcher.BeginInvoke(new Action(() => { if (!session.IsCancellationRequested) StatusText.Text = status; })),
                    receipt,
                    (name, result) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (session.IsCancellationRequested) return;
                        StatusText.Text = DescribeToolResult(name, result);
                    })));

                ProjectSession.Active.Value.ThrowIfCancellationRequested();
                Append(agent.DisplayName + "：" + reply);
                Append(receipt.Summary());
                ShowReplyBubble(receipt.Summary());
                if (receipt.HasIssue || receipt.Uncertain)
                {
                    SetState(PetState.Oops);
                }
                else if (receipt.Confirmed > 0)
                {
                    SetState(PetState.Happy);
                    ShowStatusBubble("任务成功！", 3000);
                }
                else
                {
                    SetState(PetState.Explaining);
                }
                ScheduleIdle(1200);
                StatusText.Text = receipt.Status;
                if (plan != null) plan.Complete();
            }
            catch (Exception ex)
            {
                if (ProjectSession.Active.Value.IsCancellationRequested)
                {
                    if (plan != null) plan.Cancel();
                    StatusText.Text = "会话已更新";
                    if (receipt.Uncertain || receipt.Confirmed > 0)
                        Append("上一个工程有已提交或结果未知的操作，请返回原工程核查，避免重复提交。");
                    return;
                }
                if (plan != null) plan.Fail();
                Append(receipt.Summary());
                AppLog.Error("agent 执行失败", ex);
                Append("[执行失败] " + ex.Message);
                ShowReplyBubble("[执行失败] " + ex.Message);
                SetState(PetState.Oops);
                ScheduleIdle(2000);
                StatusText.Text = "出错";
            }
            finally
            {
                ClosePlan();
                _busy = false;
                AppendText(Environment.NewLine);
            }
        }

        private static string BuildAgentPrompt(AgentConfig agent, string blockHint, ActiveContext activeContext = null)
        {
            var builder = new StringBuilder();
            var canWrite = agent?.AllowsWrites == true;
            builder.AppendLine(AgentPlaybook.Build(canWrite));
            builder.AppendLine("纯概念问题可直接回答；涉及西门子 Openness 的规范、定义、文档依据时先调用 search_knowledge 查知识库并注明来源。优先给结论，再简述依据。工具步骤由界面显示。");
            builder.AppendLine("只知道编号或片段时先 find_blocks；指定网络时传 network（从1开始）。");
            builder.AppendLine("问 DB（数据块）成员、类型、初值、保持性、注释或嵌套结构时用 describe_db（默认 200、最多 500，offset 翻页），不要从被截断的 read_block / read_block_xml 原文猜；未翻完页不能声称是全部成员。");
            builder.AppendLine("本次查询被截断或未能完整解析时明确告知，不能把未读取当作不存在。");
            AppendPreferences(builder);
            if (canWrite)
            {
                builder.AppendLine("只在用户明确要求时修改。优先 insert_network 或 patch_block，必要时才用 write_block_xml。");
                builder.AppendLine("用户要 SCL / 结构化文本 / 算法、循环、数学运算、字符串或数组处理时用 write_scl_source（source 是完整单个 FC/FB 的 SCL 源码，声明块名必须与 block 完全一致）；不要用 insert_network 或 write_block_xml 冒充写 SCL。");
                builder.AppendLine("仅以本机成功回执为写入依据，已返回编译结果就不再重复编译。");
                builder.AppendLine("[insert_network 的 series 元素写法]");
                builder.AppendLine("{\"kind\":\"contact\",\"symbol\":[\"DB名\",\"成员名\"],\"negated\":false}");
                builder.AppendLine("{\"kind\":\"coil\",\"symbol\":[\"DB名\",\"成员名\"],\"coil\":\"coil|set|reset\"}");
                builder.AppendLine("{\"kind\":\"parallel\",\"parallel\":[ {\"kind\":\"contact\",...}, {\"series\":[ ...串联链... ]} ]}   // 分支可以是一条链，但数组至少 2 项");
                builder.AppendLine("parallel 数组必须至少 2 个分支；只有 1 个条件时直接写普通元件，不要套 parallel。");
                builder.AppendLine("{\"kind\":\"ton\",\"instance\":\"背景块名\",\"pt\":\"T#5S\"}   或   {\"kind\":\"tof\",...}");
                builder.AppendLine("{\"kind\":\"compare\",\"op\":\"ge|le|eq|ne|gt|lt\",\"symbol\":[\"DB\",\"成员\"],\"value\":\"1\",\"type\":\"Int\"}");
                builder.AppendLine("{\"kind\":\"call\",\"block\":\"被调用块名\",\"blockType\":\"FC\"}");
                builder.AppendLine("{\"kind\":\"ctud\",\"instance\":\"计数器背景块\",\"type\":\"Int\",\"value\":\"0\",\"cu\":[\"DB\",\"成员\"],\"r\":[\"DB\",\"成员\"],\"cv\":[\"DB\",\"成员\"]}");
                // 本轮新增的基础运算/传送/转换/边沿：详细字段见 tools.json 与 auto-programming 技能。
                builder.AppendLine("{\"kind\":\"add\",\"in1\":[\"DB\",\"A\"],\"in2\":[\"DB\",\"B\"],\"out\":[\"DB\",\"Sum\"],\"type\":\"Int\"}  // sub/mul/div/mod 同形；in1/in2 也可写单项纯数字常量；en/eno 可串联");
                builder.AppendLine("{\"kind\":\"move\",\"in1\":[\"DB\",\"Src\"],\"out\":[\"DB\",\"Dst\"],\"type\":\"Int\"}");
                builder.AppendLine("{\"kind\":\"convert\",\"in1\":[\"DB\",\"A\"],\"out\":[\"DB\",\"R\"],\"type\":\"Int\",\"destType\":\"Real\"}");
                builder.AppendLine("{\"kind\":\"pcontact\",\"symbol\":[\"DB\",\"Sensor\"],\"bit\":[\"DB\",\"EdgeMem\"]}   // ncontact 同形；bit 必填且不能等于 symbol");
            }
            if (!string.IsNullOrWhiteSpace(blockHint))
            {
                builder.AppendLine();
                builder.AppendLine("[本次目标块] " + blockHint + "（用户没点名时优先用它）");
            }
            // Appended only when a context was actually resolved for an agent
            // that is allowed to receive project data. With null context the
            // old prompt is byte-for-byte unchanged.
            var activeLine = ActiveContextLogic.PromptLine(activeContext, agent?.AllowsProject == true);
            if (!string.IsNullOrEmpty(activeLine))
            {
                builder.AppendLine();
                builder.AppendLine(activeLine);
            }

            builder.AppendLine();
            builder.AppendLine("[角色设定]");
            builder.Append(agent == null || string.IsNullOrWhiteSpace(agent.SystemPrompt)
                ? AgentsStore.DefaultSystemPrompt
                : agent.SystemPrompt);
            return builder.ToString();
        }

        private static string DescribeToolResult(string name, ToolResult result)
        {
            if (result == null) return ToolPolicy.IsWrite(name) ? "写入结果需核查" : "工具无回执";
            if (result.Wrote && !result.Stop && !result.RolledBack) return "已写入";
            if (result.RolledBack) return "写入失败，已回滚";
            if (!ToolPolicy.IsWrite(name))
            {
                var failed = result.Stop || !string.IsNullOrEmpty(result.Code);
                if (name == "compile") return failed ? "编译未通过" : "编译完成";
                return failed ? "未读到结果" : "读取完成";
            }
            if (result.Code == "USER_CANCELLED") return "已取消，未写入";
            if (result.Code == "READ_ONLY") return "只读学习，未写入";
            if (result.PreviewOnly || result.Code == "NO_CHANGE" || result.Code == "USER_CANCELLED"
                || result.Code == "PROJECT_CHANGED" || result.Code == "REVIEW_STALE"
                || result.Code == "REVIEW_TIMEOUT" || result.Code == "BACKUP_FAILED") return "未写入";
            if (result.Code == "WRITE_UNCERTAIN" || result.Code == "DELETE_UNVERIFIED"
                || result.Code == "READBACK_FAILED" || result.Stop) return "写入结果需核查";
            return "操作失败";
        }

        private static void AppendPreferences(StringBuilder builder)
        {
            var preferences = PreferenceMemory.BuildContext(AppPaths.Dir);
            if (string.IsNullOrWhiteSpace(preferences)) return;
            builder.AppendLine();
            builder.AppendLine(preferences.TrimEnd());
        }

        private async Task ExecuteEditLegacyAsync(string text, ProjectCommand command)
        {
            _busy = true;
            SetState(PetState.Working);
            ShowStatusBubble("正在读取工程…");
            StatusText.Text = "读取块…";
            try
            {
                var blockName = command.Block;
                if (string.IsNullOrWhiteSpace(blockName))
                {
                    // 没说块名就用当前在博途里打开的那个块
                    blockName = await ResolveActiveBlockAsync();
                }

                if (string.IsNullOrWhiteSpace(blockName))
                {
                    // 退一步：从这句话里找工程中真实存在的块名（例如"给异常保护加一个网络"）
                    blockName = await MatchBlockFromTextAsync(text);
                }

                if (string.IsNullOrWhiteSpace(blockName))
                {
                    const string needBlock = "先告诉我要改哪个块，或者把那个块在博途里打开再试。";
                    Append(needBlock);
                    ShowReplyBubble(needBlock);
                    SetState(PetState.Oops);
                    ScheduleIdle(1800);
                    StatusText.Text = "没有目标块";
                    return;
                }

                Append("（目标块：" + blockName + "）");

                var read = await TiaBridgeClient.ExecuteAsync(
                    "read_block",
                    new BridgeRequestData { Block = blockName });
                if (read == null || !read.Ok || read.Data == null)
                {
                    var error = FormatBridgeError(read == null ? null : read.Error);
                    Append("博途：" + error);
                    ShowReplyBubble(error);
                    SetState(PetState.Oops);
                    ScheduleIdle(2000);
                    StatusText.Text = "读取失败";
                    return;
                }

                var current = read.Data.Context;
                var agent = AgentsStore.Active;
                if (agent == null || !agent.Ready)
                {
                    const string noAgent = "还没有可用的模型，无法生成网络。";
                    Append(noAgent);
                    ShowReplyBubble(noAgent);
                    SetState(PetState.Oops);
                    ScheduleIdle(1800);
                    StatusText.Text = "未配置模型";
                    return;
                }

                SetState(PetState.Thinking);
                ShowStatusBubble("正在思考…");
                string lastError = null;
                for (var round = 1; round <= 3; round++)
                {
                    StatusText.Text = round == 1 ? "生成网络…" : "修正第 " + round + " 版…";
                    var prompt = BuildEditPrompt(current, text, lastError);
                    var buffer = new StringBuilder();
                    await AiClient.StreamAsync(
                        agent,
                        new List<ChatTurn>(),
                        prompt,
                        string.Empty,
                        delta => buffer.Append(delta),
                        null,
                        CancellationToken.None);

                    var spec = ExtractJson(buffer.ToString());
                    if (spec == null)
                    {
                        lastError = "没有输出 JSON";
                        Append("[第 " + round + " 版没有给出 JSON]");
                        continue;
                    }

                    var response = await TiaBridgeClient.ExecuteAsync(
                        "edit_block",
                        new BridgeRequestData { Block = blockName, Spec = spec });
                    if (response != null && response.Ok && response.Data != null)
                    {
                        Append("博途：" + response.Data.Text);
                        ShowReplyBubble(response.Data.LocalSummary);
                        SetState(PetState.Happy);
                        ShowStatusBubble("任务成功！", 3000);
                        ScheduleIdle(1200);
                        StatusText.Text = "已写回并编译";
                        return;
                    }

                    if (ChangeReview.StopAfter(response?.Error))
                    {
                        Append(response?.Error?.Message ?? "没有收到写入结果，请检查目标块。");
                        StatusText.Text = response?.Error?.Code == "USER_CANCELLED" ? "已取消" : "已停止重试";
                        SetState(PetState.Idle);
                        return;
                    }
                    lastError = response == null ? "网关无响应" : FormatBridgeError(response.Error);
                    Append("[第 " + round + " 版被博途拒绝] " + firstLine(lastError));
                }

                Append("博途：三版都没通过，最后一次错误：" + Environment.NewLine + lastError);
                ShowReplyBubble("这次没改成。最后一次报错：" + Environment.NewLine + lastError);
                SetState(PetState.Oops);
                ScheduleIdle(2200);
                StatusText.Text = "修改失败";
            }
            catch (Exception ex)
            {
                AppLog.Error("编辑块失败", ex);
                Append("[编辑失败] " + ex.Message);
                ShowReplyBubble("[编辑失败] " + ex.Message);
                SetState(PetState.Oops);
                ScheduleIdle(2000);
                StatusText.Text = "出错";
            }
            finally
            {
                _busy = false;
                AppendText(Environment.NewLine);
            }
        }

        private static string firstLine(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var line = value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return line ?? string.Empty;
        }

        private static string BuildEditPrompt(string currentBlock, string request, string lastError)
        {
            var builder = new StringBuilder();
            builder.AppendLine(EditPromptRules);
            builder.AppendLine();
            builder.AppendLine("当前块结构：");
            builder.AppendLine(currentBlock);
            builder.AppendLine();
            builder.AppendLine("用户要求：" + request);
            if (!string.IsNullOrWhiteSpace(lastError))
            {
                builder.AppendLine();
                builder.AppendLine("上一版被博途拒绝，错误信息：");
                builder.AppendLine(lastError);
                builder.AppendLine("请修正后重新输出完整 JSON。");
            }

            return builder.ToString();
        }

        private static string ExtractJson(string reply)
        {
            if (string.IsNullOrWhiteSpace(reply))
            {
                return null;
            }

            var start = reply.IndexOf('{');
            var end = reply.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            return reply.Substring(start, end - start + 1);
        }

        /// <summary>
        /// 没指定块名、也识别不到当前打开的块时，退一步：拿工程块清单和用户这句话比对，
        /// 找出句子里出现的块名（"给异常保护加一个网络" -> 异常保护）。
        /// </summary>
        private async Task<string> MatchBlockFromTextAsync(string text)
        {
            try
            {
                var response = await TiaBridgeClient.ExecuteAsync("list_blocks", new BridgeRequestData());
                if (response == null || !response.Ok || response.Data == null || string.IsNullOrWhiteSpace(response.Data.Text))
                {
                    return null;
                }

                string best = null;
                foreach (var line in response.Data.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var match = Regex.Match(line.Trim(), @"^-\s*\d+\s+(?<name>.+?)\s+\[");
                    if (!match.Success)
                    {
                        continue;
                    }

                    var name = match.Groups["name"].Value.Trim();
                    if (name.Length < 2)
                    {
                        continue;
                    }

                    if (text.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                        && (best == null || name.Length > best.Length))
                    {
                        best = name;
                    }
                }

                return best;
            }
            catch (Exception ex)
            {
                AppLog.Error("按文本匹配块名失败", ex);
                return null;
            }
        }

        private static int _scanInProgress;
        internal static async Task<string> ResolveActiveBlockAsync()
        {
            // A timed out UIA call can still be running. Do not queue more or reuse stale answers.
            if (Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0) return null;
            var resolving = Task.Run(() =>
            {
                try
                {
                    string block;
                    return ActiveLadResolver.TryGetBlockName(out block) ? block : null;
                }
                finally { Interlocked.Exchange(ref _scanInProgress, 0); }
            });
            var completed = await Task.WhenAny(resolving, Task.Delay(30000));
            return completed == resolving ? await resolving : null;
        }

        internal static async Task<ActiveContext> ResolveActiveContextAsync()
        {
            // Same single-flight guard and timeout as ResolveActiveBlockAsync.
            // A timed-out scan may still be running: do not queue another one.
            if (Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0) return null;
            var resolving = Task.Run(() =>
            {
                try
                {
                    ActiveContext context;
                    return ActiveLadResolver.TryGetActive(out context) ? context : null;
                }
                finally { Interlocked.Exchange(ref _scanInProgress, 0); }
            });
            var completed = await Task.WhenAny(resolving, Task.Delay(30000));
            return completed == resolving ? await resolving : null;
        }
        private async Task<string> StreamAssistantAsync(
            AgentConfig agent,
            string text,
            string context)
        {
            Append(agent.DisplayName + "：");
            var buffer = new StringBuilder();
            var session = ProjectSession.Active.Value;
            session.ThrowIfCancellationRequested();
            if (_historyScope != agent.HistoryScope)
            {
                _history.Clear();
                _historyScope = agent.HistoryScope;
            }
            var history = _history.ToList();
            _pendingMemoryCandidate = null;
            var cards = KnowledgeCards.Match(text);
            var preferenceContext = PreferenceMemory.BuildContext(AppPaths.Dir);
            var knowledgeContext = KnowledgeCards.BuildContext(cards);
            var publicContext = string.Join(Environment.NewLine + Environment.NewLine,
                new[] { preferenceContext, knowledgeContext }.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray());
            Action<string> onDelta = delta =>
            {
                if (session.IsCancellationRequested) return;
                buffer.Append(delta);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!session.IsCancellationRequested)
                    {
                        if (_busy && _petState == PetState.Thinking && !string.IsNullOrWhiteSpace(delta))
                            SetState(PetState.Explaining);
                        AppendInline(delta);
                    }
                }));
            };
            Action<string> onStatus = status =>
                Dispatcher.BeginInvoke(new Action(() => { if (!session.IsCancellationRequested) StatusText.Text = status; }));
            try
            {
                await AiClient.StreamAsync(agent, history, text, context, onDelta, onStatus, session, null, publicContext);
            }
            catch (AiRequestException ex) when (agent.IsCloud && buffer.Length == 0 && !session.IsCancellationRequested)
            {
                var fallback = MemoryPolicy.CreateNonMemoryFallback(agent);
                if (fallback == null) throw;
                try { AppLog.Info("云端托管失败，自动切本机 API 通道重试：" + ex.Message); } catch { }
                StatusText.Text = "云端不可用，已切本机 API 通道重试…";
                AppendInline(Environment.NewLine + "（云端通道不可用，已自动切到本机 API 通道重试）" + Environment.NewLine);
                await AiClient.StreamAsync(fallback, history, text, context, onDelta, onStatus, session, null, publicContext);
            }

            session.ThrowIfCancellationRequested();
            var reply = buffer.ToString();
            if (!string.IsNullOrWhiteSpace(reply) && _petState == PetState.Thinking)
                SetState(PetState.Explaining);
            var citations = KnowledgeCards.CitationText(cards);
            if (!string.IsNullOrEmpty(citations))
            {
                reply = reply.TrimEnd() + Environment.NewLine + Environment.NewLine + citations;
                var citationUpdate = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!session.IsCancellationRequested) Append(Environment.NewLine + citations);
                }));
            }
            var candidate = PreferenceMemory.ExtractCandidate(text);
            if (!string.IsNullOrEmpty(candidate))
            {
                _pendingMemoryCandidate = candidate;
                var notice = "候选记忆：" + candidate + Environment.NewLine + "输入 /记住 保存，或 /忽略 丢弃。";
                var memoryUpdate = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!session.IsCancellationRequested) Append(Environment.NewLine + notice);
                }));
            }
            _history.Add(new ChatTurn("user", text));
            _history.Add(new ChatTurn("assistant", reply));
            TrimHistory();
            return reply;
        }

        private string BuildReadContext(BridgeResultData data)
        {
            var parts = new List<string>();
            var current = SafeContext();
            if (!string.IsNullOrWhiteSpace(current))
            {
                parts.Add(current);
            }

            if (data != null && !string.IsNullOrWhiteSpace(data.Context))
            {
                parts.Add("[本次工程读取结果]" + Environment.NewLine + data.Context);
            }

            if (data != null && data.Truncated)
            {
                parts.Add("读取内容已截断，回答时必须明确这一限制，并建议用户指定网络继续询问。");
            }

            if (data != null && data.Partial)
            {
                parts.Add("部分结构未能完整解析，原始 XML 已保留。回答时必须说明 partial=true，不得声称完整重建了所有连接。");
            }

            return string.Join(Environment.NewLine + Environment.NewLine, parts);
        }

        private static string FormatBridgeError(BridgeError error)
        {
            if (error == null)
            {
                return "网关没有返回有效错误信息。";
            }

            var builder = new StringBuilder(error.Message ?? "工程操作失败。");
            if (error.Details != null && error.Details.Plcs != null && error.Details.Plcs.Count > 0)
            {
                builder.AppendLine();
                builder.Append("可选 PLC：" + string.Join("、", error.Details.Plcs));
            }

            if (error.Details != null && error.Details.Blocks != null && error.Details.Blocks.Count > 0
                && (string.IsNullOrEmpty(error.Message)
                    || (error.Message.IndexOf("当前块：", StringComparison.Ordinal) < 0
                        && error.Message.IndexOf("相关块：", StringComparison.Ordinal) < 0
                        && error.Message.IndexOf("工程里的块：", StringComparison.Ordinal) < 0)))
            {
                builder.AppendLine();
                builder.Append("相关块：" + string.Join("、", error.Details.Blocks));
            }

            return builder.ToString();
        }

        private void TrimHistory()
        {
            var max = Math.Max(2, AgentsStore.Current.MaxHistoryTurns);
            while (_history.Count > max * 2)
            {
                _history.RemoveAt(0);
            }
        }

        private string SafeContext()
        {
            var info = _selection;
            var parts = new List<string>();
            if (info != null && !string.IsNullOrWhiteSpace(info.Project))
            {
                parts.Add("工程：" + info.Project);
            }

            if (info != null && !string.IsNullOrWhiteSpace(info.Label))
            {
                parts.Add("选中对象：" + info.Label
                          + (string.IsNullOrWhiteSpace(info.Type) ? string.Empty : "（" + info.Type + "）"));
            }

            if (info != null && !string.IsNullOrWhiteSpace(info.Path))
            {
                parts.Add("对象路径：" + info.Path);
            }

            return string.Join(Environment.NewLine, parts);
        }

        #endregion

        #region 状态与日志

        private void ScheduleIdle(int milliseconds)
        {
            if (_idleTimer == null)
            {
                _idleTimer = new DispatcherTimer();
                _idleTimer.Tick += (s, args) =>
                {
                    _idleTimer.Stop();
                    if (!_busy && _petState != PetState.Sleeping)
                    {
                        SetState(PetState.Idle);
                    }
                };
            }

            _idleTimer.Stop();
            _idleTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            _idleTimer.Start();
        }

        private void DraftNotes(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (string.IsNullOrWhiteSpace(Input.Text))
            {
                Input.Text = "/笔记 ";
                Input.CaretIndex = Input.Text.Length;
                StatusText.Text = "本机笔记";
            }
            else if (!ProjectNotes.Handles(Input.Text))
            {
                StatusText.Text = "请先处理草稿";
                Append("已保留当前草稿。要保存为本机笔记，请在内容前加 /笔记 和空格。");
            }
            Input.Focus();
        }

        private void Draft(object sender, RoutedEventArgs e)
        {
            var prompt = (string)((UI.Button)sender).Tag;
            if (prompt == "/查块 ")
            {
                if (string.IsNullOrWhiteSpace(Input.Text)) Input.Text = prompt;
                else if (!Input.Text.TrimStart().StartsWith("/查块", StringComparison.Ordinal))
                {
                    StatusText.Text = "已保留草稿";
                    Append("已保留草稿。要在本机查找程序块，请输入 /查块 关键词。");
                }
                Input.CaretIndex = Input.Text.Length;
                Input.Focus();
                return;
            }
            int start = Input.SelectionStart;
            Input.SelectedText = prompt;
            Input.Select(start + prompt.Length, 0);
            Input.Focus();
        }

        #region 快捷操作菜单

        private bool _quickMenuBuilt;

        /// <summary>把 QuickActions 的分组数据变成 ContextMenu 项；只构建一次，不触碰宠物已有的右键菜单。</summary>
        private void BuildQuickMenu()
        {
            if (_quickMenuBuilt || QuickMenu == null) return;
            _quickMenuBuilt = true;
            QuickMenu.Items.Clear();
            var first = true;
            foreach (var group in QuickActions.Groups)
            {
                if (!first) QuickMenu.Items.Add(new UI.Separator { Margin = new Thickness(6, 3, 6, 3) });
                first = false;
                var title = new UI.MenuItem
                {
                    Header = group.Title,
                    IsEnabled = false,
                    Focusable = false,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x31, 0x5C, 0xC1)),
                    Padding = new Thickness(10, 4, 10, 2),
                    ToolTip = group.Hint
                };
                QuickMenu.Items.Add(title);
                foreach (var item in group.Items)
                {
                    var mi = new UI.MenuItem
                    {
                        Header = item.Header,
                        Tag = item.Command,
                        ToolTip = item.ToolTipText
                    };
                    System.Windows.Automation.AutomationProperties.SetName(mi, item.Header);
                    System.Windows.Automation.AutomationProperties.SetHelpText(mi, item.ToolTipText);
                    mi.Click += OnQuickMenuItemClick;
                    QuickMenu.Items.Add(mi);
                }
            }
        }

        private void OnQuickMenuButtonClick(object sender, RoutedEventArgs e)
        {
            BuildQuickMenu();
            if (QuickMenu == null) return;
            QuickMenu.PlacementTarget = QuickMenuButton;
            QuickMenu.Placement = PlacementMode.Bottom;
            QuickMenu.IsOpen = true;
        }

        private void OnQuickMenuItemClick(object sender, RoutedEventArgs e)
        {
            var menuItem = sender as UI.MenuItem;
            var command = menuItem == null ? null : menuItem.Tag as string;
            var action = QuickActions.Find(command);
            if (action == null) return;
            ApplyQuickAction(action);
        }

        /// <summary>菜单项只填输入框，草稿非空时原样保留；从不调用 SendAsync。</summary>
        private void ApplyQuickAction(QuickActionItem action)
        {
            var result = QuickActions.ApplyToDraft(Input.Text, action);
            if (result.Applied && !string.Equals(Input.Text, result.Text, StringComparison.Ordinal))
                Input.Text = result.Text;

            if (result.Applied)
            {
                Input.CaretIndex = Input.Text.Length;
                if (_pendingImage != null && action.Command.Trim() != "/识图")
                    StatusText.Text = "已填入；当前有已粘贴图片，回车会按识图发送（可先移除图片）";
                else
                    StatusText.Text = result.Message;
            }
            else
            {
                StatusText.Text = "已保留草稿";
                Append(result.Message);
            }

            // ContextMenu 关闭时会把焦点还给按钮；等弹出层收尾后再把焦点放回输入框。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!Input.IsVisible) return;
                Input.Focus();
                Input.CaretIndex = Input.Text.Length;
            }), DispatcherPriority.Input);
        }

        #endregion

        private void Append(string text)
        {
            text = text ?? "";
            bool diagnostic = text.StartsWith("【本地检查】", StringComparison.Ordinal);
            bool mine = text.StartsWith("你：", StringComparison.Ordinal);
            var prefix = AgentName.Text + "：";
            if (mine) text = text.Substring(2);
            else if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text.Substring(prefix.Length);
            bool error = text.StartsWith("[") && (text.Contains("失败") || text.Contains("错误") || text.Contains("出错"));
            var box = new ChatMessageBox
            {
                FontSize = 13.5,
                Foreground = mine ? Brushes.White :
                    new SolidColorBrush(error ? Color.FromRgb(157,49,36) : Color.FromRgb(34,54,96))
            };
            box.SetMarkdown(text);
            var card = new UI.Border
            {
                HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Margin = mine ? new Thickness(32,5,0,5) : new Thickness(0,5,16,5),
                CornerRadius = mine ? new CornerRadius(16,16,4,16) : new CornerRadius(4,16,16,16),
                Background = mine ? new SolidColorBrush(Color.FromRgb(52,101,215)) :
                    diagnostic ? new SolidColorBrush(Color.FromRgb(225,237,255)) : Brushes.White,
                BorderBrush = diagnostic ? new SolidColorBrush(Color.FromRgb(93,143,237)) : null,
                BorderThickness = diagnostic ? new Thickness(3,0,0,0) : new Thickness(0),
                Padding = new Thickness(12,9,12,9), Child = box
            };
            Messages.Children.Add(card);
            _lastMessage = box;
            _lastRawMessage = text;
            _messageSize += box.DisplayLength;
            TrimMessages();
            LogScroll.ScrollToEnd();
        }

        private void AppendInline(string text)
        {
            if (_lastMessage == null) { Append(text); return; }
            bool follow = LogScroll.ScrollableHeight - LogScroll.VerticalOffset < 24;
            _lastRawMessage = (_lastRawMessage ?? string.Empty) + (text ?? string.Empty);
            var before = _lastMessage.DisplayLength;
            _lastMessage.SetMarkdown(_lastRawMessage);
            _messageSize += _lastMessage.DisplayLength - before;
            TrimMessages();
            if (follow) LogScroll.ScrollToEnd();
        }

        private void AppendText(string text)
        {
            if (!string.IsNullOrWhiteSpace(text)) AppendInline(text);
        }

        private void TrimMessages()
        {
            const int limit = 24000;
            while (Messages.Children.Count > 1 && (_messageSize > limit || Messages.Children.Count > 100))
            {
                var first = (UI.Border)Messages.Children[0];
                // The live execution-plan card is not a chat bubble and must
                // never be dropped by history trimming while the turn runs.
                if (ReferenceEquals(first, _planHost)) break;
                _messageSize -= ((ChatMessageBox)first.Child).DisplayLength;
                Messages.Children.RemoveAt(0);
            }
            var raw = _lastRawMessage ?? string.Empty;
            if (raw.Length > limit)
            {
                _lastRawMessage = raw.Substring(raw.Length - limit);
                _lastMessage.SetMarkdown(_lastRawMessage);
                _messageSize = limit;
            }
        }

        #endregion
    }
}
