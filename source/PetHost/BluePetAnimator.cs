using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TiaAssistant.AddIn
{
    /// <summary>
    /// 动态皮肤逐帧动画。皮肤来源要么是内置的 bluepet 资源，要么是
    /// %APPDATA%\TiaAssistant\skins\&lt;name&gt;\ 下导入的 animation.json + pet-sprites.png。
    /// </summary>
    internal sealed class BluePetAnimator
    {
        private const string BuiltInSkin = "bluepet";
        internal const string XiaoboSkin = "xiaobo";
        internal const string MiMoSkin = "mimo";
        private const string XiaoboResourceRoot = "pack://application:,,,/TiaAssistant.PetHost;component/Assets/Xiaobo/";
        private const string MiMoResourceRoot = "pack://application:,,,/TiaAssistant.PetHost;component/Assets/MiMo/";

        private static readonly Dictionary<string, SkinRuntime> Cache =
            new Dictionary<string, SkinRuntime>(StringComparer.OrdinalIgnoreCase);

        private readonly Image _target;
        private readonly DispatcherTimer _timer;
        private StateRuntime _state;
        private string _stateId;
        private int _index;
        private bool _paused;
        private bool _singleCycle;
        private readonly Stopwatch _clock = new Stopwatch();
        private double _nextDueMs;

        public BluePetAnimator(Image target)
        {
            _target = target;
            _timer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _timer.Tick += OnTick;
        }

        public event Action<string> Completed;

        public static bool IsDynamic
        {
            get { return !string.IsNullOrWhiteSpace(AgentsStore.Current.Ui.DynamicSkin); }
        }

        public static bool IsXiaobo
        {
            get
            {
                return string.Equals((AgentsStore.Current.Ui.DynamicSkin ?? string.Empty).Trim(),
                    XiaoboSkin, StringComparison.OrdinalIgnoreCase);
            }
        }

        public static bool IsMiMo
        {
            get
            {
                return string.Equals((AgentsStore.Current.Ui.DynamicSkin ?? string.Empty).Trim(),
                    MiMoSkin, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>像素图皮肤（小博 112×112、MiMo v2 224×224）：按最近邻缩放，保持像素边缘。</summary>
        private static bool IsPixelArt
        {
            get { return IsXiaobo || IsMiMo; }
        }

        public static void Invalidate()
        {
            Cache.Clear();
        }

        /// <summary>按状态名播放；未找到该状态时回退到 idle。返回是否命中了可播放的皮肤。</summary>
        public bool Play(string stateId)
        {
            return PlayCore(stateId, false, true);
        }

        /// <summary>只播一轮后触发 Completed，用于 click / wave 等过渡动作。</summary>
        public bool PlayOnce(string stateId)
        {
            return PlayCore(stateId, true, false);
        }

        private bool PlayCore(string stateId, bool singleCycle, bool allowFallback)
        {
            var runtime = LoadSkin(AgentsStore.Current.Ui.DynamicSkin);
            if (runtime == null)
            {
                return false;
            }

            StateRuntime state;
            if (!runtime.States.TryGetValue(stateId ?? string.Empty, out state))
            {
                if (!allowFallback
                    || (!TryResolveLegacyState(runtime, stateId, out state)
                        && !runtime.States.TryGetValue("idle", out state)))
                {
                    return false;
                }
            }

            _stateId = stateId;
            _state = state;
            _index = 0;
            _singleCycle = singleCycle;

            _timer.Stop();
            _clock.Reset();
            Show();
            if (!_paused)
            {
                _nextDueMs = Math.Max(1, state.Durations[0]);
                _clock.Restart();
                _timer.Interval = TimeSpan.FromMilliseconds(_nextDueMs);
                _timer.Start();
            }

            return true;
        }

        private static bool TryResolveLegacyState(SkinRuntime runtime, string stateId, out StateRuntime state)
        {
            state = null;
            if (string.Equals(stateId, "work", StringComparison.OrdinalIgnoreCase))
            {
                return runtime.States.TryGetValue("check", out state);
            }
            if (string.Equals(stateId, "check", StringComparison.OrdinalIgnoreCase))
            {
                return runtime.States.TryGetValue("work", out state);
            }
            return false;
        }

        public void Stop()
        {
            _timer.Stop();
            _clock.Reset();
            _state = null;
            _singleCycle = false;
        }

        /// <summary>
        /// 拖动 / 换边时暂停换帧：窗口移动过程中内容变化会被 DWM 复制成旧帧残留。
        /// </summary>
        public void SetPaused(bool paused)
        {
            if (_paused == paused)
            {
                return;
            }

            _paused = paused;
            _timer.Stop();
            _clock.Reset();

            if (!paused && _state != null)
            {
                _nextDueMs = Math.Max(1, _state.Durations[Math.Min(_index, _state.Durations.Length - 1)]);
                _clock.Restart();
                _timer.Interval = TimeSpan.FromMilliseconds(_nextDueMs);
                _timer.Start();
            }
        }

        private ImageSource _original;
        private bool _mirror;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource, BitmapSource> Mirrors =
            new System.Runtime.CompilerServices.ConditionalWeakTable<BitmapSource, BitmapSource>();

        internal void Face(bool mirror)
        {
            _mirror = mirror;
            Present(_original);
        }

        internal void Present(ImageSource source)
        {
            _original = source;
            RenderOptions.SetBitmapScalingMode(_target,
                IsPixelArt ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
            if (_mirror && source is BitmapSource bitmap)
                source = Mirrors.GetValue(bitmap, original =>
                {
                    var image = new TransformedBitmap(original, new ScaleTransform(-1, 1));
                    image.Freeze();
                    return image;
                });
            _target.Source = source;
        }

        private void Show() => Present(_state.Frames[_index]);

        private void OnTick(object sender, EventArgs e)
        {
            _timer.Stop();

            if (_state == null)
            {
                return;
            }

            var elapsed = _clock.Elapsed.TotalMilliseconds;
            var guard = 0;
            while (_state != null && elapsed >= _nextDueMs - 0.5 && guard++ < 2000)
            {
                _index++;
                if (_index >= _state.Frames.Length)
                {
                    if (!_state.Loop || _singleCycle)
                    {
                        var finished = _stateId;
                        _state = null;
                        _singleCycle = false;
                        _clock.Reset();
                        var handler = Completed;
                        if (handler != null)
                        {
                            handler(finished);
                        }

                        return;
                    }

                    _index = 0;
                }

                _nextDueMs += Math.Max(1, _state.Durations[_index]);
            }

            if (_state == null) return;
            Show();
            // 以开始播放为基准累计到期时间，而不是每次 Tick 后重新数一整帧；避免 DispatcherTimer 的误差累积。
            var wait = _nextDueMs - _clock.Elapsed.TotalMilliseconds;
            _timer.Interval = TimeSpan.FromMilliseconds(wait < 1 ? 1 : wait);
            _timer.Start();
        }

        private static SkinRuntime LoadSkin(string skin)
        {
            if (string.IsNullOrWhiteSpace(skin))
            {
                return null;
            }

            SkinRuntime cached;
            if (Cache.TryGetValue(skin, out cached))
            {
                return cached;
            }

            if (string.Equals(skin, XiaoboSkin, StringComparison.OrdinalIgnoreCase))
            {
                return LoadXiaobo();
            }

            if (string.Equals(skin, MiMoSkin, StringComparison.OrdinalIgnoreCase))
            {
                return LoadMiMo();
            }

            string json;
            ImageSource atlas;
            if (string.Equals(skin, BuiltInSkin, StringComparison.OrdinalIgnoreCase))
            {
                json = ReadResourceText(
                    "pack://application:,,,/TiaAssistant.PetHost;component/Assets/BluePet/animation.json");
                atlas = LoadBitmap(
                    "pack://application:,,,/TiaAssistant.PetHost;component/Assets/BluePet/pet-sprites.png");
            }
            else
            {
                var dir = Path.Combine(AppPaths.SkinsDir, skin);
                var jsonPath = Path.Combine(dir, "animation.json");
                var atlasPath = Path.Combine(dir, "pet-sprites.png");
                if (!File.Exists(jsonPath) || !File.Exists(atlasPath))
                {
                    AppLog.Info("动态皮肤文件缺失：" + skin);
                    return null;
                }

                json = File.ReadAllText(jsonPath, Encoding.UTF8);
                atlas = LoadBitmap(new Uri(atlasPath, UriKind.Absolute).AbsoluteUri);
            }

            var document = Json.Read<SkinDocument>(json);
            if (document == null || document.States == null || atlas == null)
            {
                return null;
            }

            var bitmap = (BitmapSource)atlas;
            var runtime = new SkinRuntime
            {
                States = new Dictionary<string, StateRuntime>(StringComparer.OrdinalIgnoreCase)
            };

            foreach (var state in document.States)
            {
                if (state == null
                    || string.IsNullOrWhiteSpace(state.Id)
                    || state.Frames == null
                    || state.Frames.Count == 0)
                {
                    continue;
                }

                var frames = new ImageSource[state.Frames.Count];
                var durations = new int[state.Frames.Count];
                for (var i = 0; i < state.Frames.Count; i++)
                {
                    var frame = state.Frames[i];
                    var rect = frame.Atlas != null
                        ? new Int32Rect(frame.Atlas.X, frame.Atlas.Y, frame.Atlas.Width, frame.Atlas.Height)
                        : new Int32Rect(
                            i * document.FrameSize.Width,
                            0,
                            document.FrameSize.Width,
                            document.FrameSize.Height);

                    // All built-in poses occupy x=38..218, y=27..231. Keep a common pivot
                    // and breathing room for the highest success frame, including mirrored playback.
                    if (string.Equals(skin, BuiltInSkin, StringComparison.OrdinalIgnoreCase)
                        && rect.Width == 256 && rect.Height == 256)
                        rect = new Int32Rect(rect.X + 23, rect.Y + 24, 210, 210);

                    var cropped = new CroppedBitmap(bitmap, rect);
                    cropped.Freeze();
                    frames[i] = cropped;
                    durations[i] = frame.DurationMs > 0 ? frame.DurationMs : 100;
                }

                runtime.States[state.Id] = new StateRuntime
                {
                    Loop = state.Loop,
                    Frames = frames,
                    Durations = durations
                };
            }

            Cache[skin] = runtime;
            return runtime;
        }

        /// <summary>
        /// 新版小博：animations.json 的 animations 是对象（键为动作名），每个动作一张
        /// sheets/&lt;动作&gt;.png 图集，按 columns、frame_size 行优先裁格；count 为有效帧数，
        /// frame_ms 为原始帧率。只读包内随附的原始素材，不重绘、不重采样像素。
        /// </summary>
        private static SkinRuntime LoadXiaobo()
        {
            return LoadSheetSkin(XiaoboSkin, XiaoboResourceRoot);
        }

        /// <summary>
        /// MiMo 娘（可选内置像素皮肤）：与新版小博同一套清单格式，原包 animations.json + sheets
        /// 原字节嵌入 Assets/MiMo；10 个动作全部加载，walk 沿用既有约束不自动触发。
        /// </summary>
        private static SkinRuntime LoadMiMo()
        {
            return LoadSheetSkin(MiMoSkin, MiMoResourceRoot);
        }

        /// <summary>
        /// 像素皮肤公共加载器：读 animations.json 与 sheets/&lt;动作&gt;.png，按 columns、frame_size
        /// 行优先裁格并缓存。两个皮肤共用 DTO 与构建逻辑，资源根与缓存键按皮肤区分。
        /// </summary>
        private static SkinRuntime LoadSheetSkin(string skin, string resourceRoot)
        {
            SkinRuntime cached;
            if (Cache.TryGetValue(skin, out cached))
            {
                return cached;
            }

            try
            {
                var json = ReadResourceText(resourceRoot + "animations.json");
                var document = Json.Read<XiaoboManifest>(json);
                if (document == null || document.Animations == null)
                {
                    return null;
                }

                var width = document.FrameSize != null && document.FrameSize.Length >= 2 && document.FrameSize[0] > 0
                    ? document.FrameSize[0] : 112;
                var height = document.FrameSize != null && document.FrameSize.Length >= 2 && document.FrameSize[1] > 0
                    ? document.FrameSize[1] : 112;
                var runtime = new SkinRuntime
                {
                    States = new Dictionary<string, StateRuntime>(StringComparer.OrdinalIgnoreCase)
                };

                AddSheetState(runtime, resourceRoot, "idle", document.Animations.Idle, width, height);
                AddSheetState(runtime, resourceRoot, "think", document.Animations.Think, width, height);
                AddSheetState(runtime, resourceRoot, "explain", document.Animations.Explain, width, height);
                AddSheetState(runtime, resourceRoot, "work", document.Animations.Work, width, height);
                AddSheetState(runtime, resourceRoot, "error", document.Animations.Error, width, height);
                AddSheetState(runtime, resourceRoot, "success", document.Animations.Success, width, height);
                AddSheetState(runtime, resourceRoot, "sleep", document.Animations.Sleep, width, height);
                AddSheetState(runtime, resourceRoot, "wave", document.Animations.Wave, width, height);
                AddSheetState(runtime, resourceRoot, "walk", document.Animations.Walk, width, height);
                AddSheetState(runtime, resourceRoot, "click", document.Animations.Click, width, height);

                if (runtime.States.Count == 0)
                {
                    return null;
                }

                Cache[skin] = runtime;
                return runtime;
            }
            catch (Exception ex)
            {
                AppLog.Error("加载像素皮肤动画失败：" + skin, ex);
                return null;
            }
        }

        private static void AddSheetState(SkinRuntime runtime, string resourceRoot, string id, XiaoboAnimation animation, int width, int height)
        {
            if (animation == null || animation.Count <= 0 || string.IsNullOrWhiteSpace(animation.Sheet))
            {
                return;
            }

            var sheet = LoadBitmap(resourceRoot + animation.Sheet.TrimStart('/').Replace('\\', '/')) as BitmapSource;
            if (sheet == null)
            {
                return;
            }

            var columns = animation.Columns > 0 ? animation.Columns : 5;
            var frames = new ImageSource[animation.Count];
            var durations = new int[animation.Count];
            for (var i = 0; i < animation.Count; i++)
            {
                var x = (i % columns) * width;
                var y = (i / columns) * height;
                if (x + width > sheet.PixelWidth || y + height > sheet.PixelHeight)
                {
                    AppLog.Error("像素皮肤动画帧越界：" + id + " 第 " + i + " 帧", null);
                    return;
                }

                var cropped = new CroppedBitmap(sheet, new Int32Rect(x, y, width, height));
                cropped.Freeze();
                frames[i] = cropped;
                durations[i] = animation.FrameMs > 0 ? animation.FrameMs : 80;
            }

            runtime.States[id] = new StateRuntime
            {
                Loop = animation.Loop,
                Frames = frames,
                Durations = durations,
                Next = animation.Next
            };
        }

        private static string ReadResourceText(string uriText)
        {
            try
            {
                var info = Application.GetResourceStream(new Uri(uriText, UriKind.Absolute));
                if (info == null)
                {
                    return null;
                }

                using (var reader = new StreamReader(info.Stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("读取动态皮肤配置失败", ex);
                return null;
            }
        }

        private static ImageSource LoadBitmap(string uriText)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(uriText, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                AppLog.Error("加载动态皮肤图集失败", ex);
                return null;
            }
        }

        private sealed class SkinRuntime
        {
            public Dictionary<string, StateRuntime> States { get; set; }
        }

        private sealed class StateRuntime
        {
            public bool Loop { get; set; }

            public ImageSource[] Frames { get; set; }

            public int[] Durations { get; set; }

            public string Next { get; set; }
        }

        [DataContract]
        private sealed class XiaoboManifest
        {
            [DataMember(Name = "frame_size")]
            public int[] FrameSize { get; set; }

            [DataMember(Name = "pivot_px")]
            public int[] PivotPx { get; set; }

            [DataMember(Name = "origin")]
            public string Origin { get; set; }

            [DataMember(Name = "order")]
            public string Order { get; set; }

            [DataMember(Name = "animations")]
            public XiaoboAnimations Animations { get; set; }
        }

        [DataContract]
        private sealed class XiaoboAnimations
        {
            [DataMember(Name = "idle")]
            public XiaoboAnimation Idle { get; set; }

            [DataMember(Name = "think")]
            public XiaoboAnimation Think { get; set; }

            [DataMember(Name = "explain")]
            public XiaoboAnimation Explain { get; set; }

            [DataMember(Name = "work")]
            public XiaoboAnimation Work { get; set; }

            [DataMember(Name = "error")]
            public XiaoboAnimation Error { get; set; }

            [DataMember(Name = "success")]
            public XiaoboAnimation Success { get; set; }

            [DataMember(Name = "sleep")]
            public XiaoboAnimation Sleep { get; set; }

            [DataMember(Name = "wave")]
            public XiaoboAnimation Wave { get; set; }

            [DataMember(Name = "walk")]
            public XiaoboAnimation Walk { get; set; }

            [DataMember(Name = "click")]
            public XiaoboAnimation Click { get; set; }
        }

        [DataContract]
        private sealed class XiaoboAnimation
        {
            [DataMember(Name = "label")]
            public string Label { get; set; }

            [DataMember(Name = "sheet")]
            public string Sheet { get; set; }

            [DataMember(Name = "columns")]
            public int Columns { get; set; }

            [DataMember(Name = "count")]
            public int Count { get; set; }

            [DataMember(Name = "frame_ms")]
            public int FrameMs { get; set; }

            [DataMember(Name = "loop")]
            public bool Loop { get; set; }

            [DataMember(Name = "next")]
            public string Next { get; set; }
        }

        [DataContract]
        private sealed class SkinDocument
        {
            [DataMember(Name = "frameSize")]
            public SkinSize FrameSize { get; set; } = new SkinSize();

            [DataMember(Name = "states")]
            public List<SkinState> States { get; set; }
        }

        [DataContract]
        private sealed class SkinSize
        {
            [DataMember(Name = "width")]
            public int Width { get; set; } = 256;

            [DataMember(Name = "height")]
            public int Height { get; set; } = 256;
        }

        [DataContract]
        private sealed class SkinState
        {
            [DataMember(Name = "id")]
            public string Id { get; set; }

            [DataMember(Name = "loop")]
            public bool Loop { get; set; }

            [DataMember(Name = "frames")]
            public List<SkinFrame> Frames { get; set; }
        }

        [DataContract]
        private sealed class SkinFrame
        {
            [DataMember(Name = "durationMs")]
            public int DurationMs { get; set; }

            [DataMember(Name = "atlas")]
            public SkinRect Atlas { get; set; }
        }

        [DataContract]
        private sealed class SkinRect
        {
            [DataMember(Name = "x")]
            public int X { get; set; }

            [DataMember(Name = "y")]
            public int Y { get; set; }

            [DataMember(Name = "width")]
            public int Width { get; set; }

            [DataMember(Name = "height")]
            public int Height { get; set; }
        }
    }
}
