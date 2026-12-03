using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DesktopPet
{
    /// <summary>
    /// 可调参数：想改大小、速度、判定手感，只需改这里，然后运行「编译桌宠.bat」重新生成。
    /// </summary>
    internal static class PetSettings
    {
        /// <summary>窗口显示尺寸（逻辑像素 DIP，保持 1199:1312 原图比例；角色本体约 190x258）。</summary>
        public const double DisplayWidth = 300.0;
        public const double DisplayHeight = 328.0;

        /// <summary>渲染缓存宽度。约为窗口的 2 倍分辨率，高分屏下依然清晰。</summary>
        public const int RenderCacheWidth = 640;

        /// <summary>透明度不高于此值的像素视为背景残留噪点，加载时清除（不修改原图文件）。</summary>
        public const byte NoiseAlphaCutoff = 8;

        /// <summary>按下后移动超过该距离（DIP）判定为拖动。</summary>
        public const double DragThresholdDip = 6.0;

        /// <summary>按下到松开不超过该毫秒数、且没有拖动，才算“短点击”。</summary>
        public const int ShortClickMaxMs = 500;

        /// <summary>各动作每帧播放时长（毫秒），与素材 GIF 预览一致。</summary>
        public const int IdleFrameIntervalMs = 160;
        public const int WaveFrameIntervalMs = 120;
    }

    /// <summary>应用内统一时钟（毫秒）。</summary>
    internal static class PetClock
    {
        private static readonly Stopwatch Stopwatch = Stopwatch.StartNew();

        public static long NowMs { get { return Stopwatch.ElapsedMilliseconds; } }
    }

    /// <summary>单张动作帧：缩放后的位图 + 用于逐像素点击判定的透明度遮罩。</summary>
    internal sealed class PetFrame
    {
        public readonly BitmapSource Bitmap;
        public readonly int MaskWidth;
        public readonly int MaskHeight;
        public readonly byte[] AlphaMask;

        public PetFrame(BitmapSource bitmap, int maskWidth, int maskHeight, byte[] alphaMask)
        {
            Bitmap = bitmap;
            MaskWidth = maskWidth;
            MaskHeight = maskHeight;
            AlphaMask = alphaMask;
        }

        /// <summary>按窗口内归一化坐标 (0~1) 判断该点是否落在角色不透明像素上。</summary>
        public bool IsOpaqueAt(double normX, double normY, byte alphaThreshold)
        {
            if (normX < 0 || normX >= 1 || normY < 0 || normY >= 1)
                return false;

            int x = (int)(normX * MaskWidth);
            int y = (int)(normY * MaskHeight);
            if (x < 0) x = 0;
            if (y < 0) y = 0;
            if (x >= MaskWidth) x = MaskWidth - 1;
            if (y >= MaskHeight) y = MaskHeight - 1;

            return AlphaMask[y * MaskWidth + x] > alphaThreshold;
        }
    }

    /// <summary>一组动作：帧列表 + 帧间隔 + 是否循环。</summary>
    internal sealed class ActionClip
    {
        public readonly string Key;
        public readonly int FrameIntervalMs;
        public readonly bool Loop;
        public readonly List<PetFrame> Frames;

        public ActionClip(string key, int frameIntervalMs, bool loop, List<PetFrame> frames)
        {
            Key = key;
            FrameIntervalMs = frameIntervalMs;
            Loop = loop;
            Frames = frames;
        }
    }

    /// <summary>素材加载：PNG 解码、噪点清理、缩放缓存。</summary>
    internal static class PetAssetLoader
    {
        /// <summary>按文件名顺序加载一个文件夹内的全部 PNG 作为一组动作。</summary>
        public static ActionClip LoadClip(string folderPath, int frameIntervalMs, bool loop)
        {
            if (!Directory.Exists(folderPath))
                throw new DirectoryNotFoundException("找不到动作素材文件夹：\n" + folderPath);

            List<string> files = Directory.GetFiles(folderPath, "*.png")
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (files.Count == 0)
                throw new FileNotFoundException("动作文件夹内没有 PNG 图片：\n" + folderPath);

            var frames = new List<PetFrame>(files.Count);
            foreach (string file in files)
                frames.Add(LoadFrame(file));

            return new ActionClip(Path.GetFileName(folderPath), frameIntervalMs, loop, frames);
        }

        /// <summary>所有帧中不透明内容的包围盒（遮罩像素坐标），用于精确定位与防止拖出屏幕。</summary>
        public static Int32Rect GetContentBounds(IEnumerable<ActionClip> clips)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            foreach (ActionClip clip in clips)
            {
                foreach (PetFrame frame in clip.Frames)
                {
                    byte[] mask = frame.AlphaMask;
                    int w = frame.MaskWidth, h = frame.MaskHeight;
                    for (int y = 0; y < h; y++)
                    {
                        int rowStart = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            if (mask[rowStart + x] != 0)
                            {
                                if (x < minX) minX = x;
                                if (x > maxX) maxX = x;
                                if (y < minY) minY = y;
                                if (y > maxY) maxY = y;
                            }
                        }
                    }
                }
            }

            if (maxX < 0)
                return new Int32Rect(0, 0, 0, 0);

            return new Int32Rect(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        /// <summary>
        /// 解码一张 PNG 并生成显示用帧。
        /// 1) 解码后先转成预乘 Alpha（Pbgra32），再用高质量缩放缩小——
        ///    预乘空间缩放才能保证半透明边缘在任何桌面背景上都没有黑边/灰边；
        /// 2) 缩小后再清除背景里的极低透明度噪点（此时图小，处理很快）；
        /// 3) 同时提取一份透明度遮罩，供逐像素点击判定使用。
        /// </summary>
        private static PetFrame LoadFrame(string filePath)
        {
            FormatConvertedBitmap premultiplied = new FormatConvertedBitmap(
                DecodePng(filePath), PixelFormats.Pbgra32, null, 0);
            int srcW = premultiplied.PixelWidth;
            int srcH = premultiplied.PixelHeight;

            int dstW = Math.Min(PetSettings.RenderCacheWidth, srcW);
            int dstH = (int)Math.Round(dstW * ((double)srcH / srcW));
            RenderTargetBitmap scaled = RenderScaled(premultiplied, dstW, dstH);

            byte[] pixels = new byte[dstW * dstH * 4];
            scaled.CopyPixels(pixels, dstW * 4, 0);
            ClearBackgroundNoise(pixels, PetSettings.NoiseAlphaCutoff);

            var frameBitmap = new WriteableBitmap(dstW, dstH, 96, 96, PixelFormats.Pbgra32, null);
            frameBitmap.WritePixels(new Int32Rect(0, 0, dstW, dstH), pixels, dstW * 4, 0);
            frameBitmap.Freeze();

            byte[] alphaMask = new byte[dstW * dstH];
            for (int p = 0, idx = 3; p < alphaMask.Length; p++, idx += 4)
                alphaMask[p] = pixels[idx];

            return new PetFrame(frameBitmap, dstW, dstH, alphaMask);
        }

        private static BitmapSource DecodePng(string filePath)
        {
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                return decoder.Frames[0];
            }
        }

        private static void ClearBackgroundNoise(byte[] pbgraPixels, byte cutoff)
        {
            for (int i = 0; i < pbgraPixels.Length; i += 4)
            {
                if (pbgraPixels[i + 3] <= cutoff)
                {
                    pbgraPixels[i] = 0;
                    pbgraPixels[i + 1] = 0;
                    pbgraPixels[i + 2] = 0;
                    pbgraPixels[i + 3] = 0;
                }
            }
        }

        private static RenderTargetBitmap RenderScaled(BitmapSource source, int width, int height)
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }

        /// <summary>裁取角色头部生成托盘图标句柄（HICON），调用方负责 DestroyIcon。</summary>
        public static IntPtr CreateTrayIconHandle(PetFrame frame, Int32Rect contentBoundsInMaskPx)
        {
            const int IconSize = 32;
            int side = Math.Max(1, (int)Math.Round(contentBoundsInMaskPx.Height * 0.6));
            int cropX = Math.Max(0, Math.Min(frame.MaskWidth - side,
                contentBoundsInMaskPx.X + contentBoundsInMaskPx.Width / 2 - side / 2));
            int cropY = Math.Max(0, Math.Min(frame.MaskHeight - side, contentBoundsInMaskPx.Y));
            var cropped = new CroppedBitmap(frame.Bitmap, new Int32Rect(cropX, cropY, side, side));

            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(cropped, new Rect(0, 0, IconSize, IconSize));
            }

            var rtb = new RenderTargetBitmap(IconSize, IconSize, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            byte[] px = new byte[IconSize * IconSize * 4];
            rtb.CopyPixels(px, IconSize * 4, 0);

            // WPF 输出的是预乘值，GDI+ 的 32bppArgb 需要还原成普通 Alpha
            for (int i = 0; i < px.Length; i += 4)
            {
                int a = px[i + 3];
                if (a == 0 || a == 255)
                    continue;
                px[i] = (byte)Math.Min(255, px[i] * 255 / a);
                px[i + 1] = (byte)Math.Min(255, px[i + 1] * 255 / a);
                px[i + 2] = (byte)Math.Min(255, px[i + 2] * 255 / a);
            }

            using (var bmp = new Drawing.Bitmap(IconSize, IconSize, Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                var data = bmp.LockBits(new Drawing.Rectangle(0, 0, IconSize, IconSize),
                    Drawing.Imaging.ImageLockMode.WriteOnly, Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    for (int y = 0; y < IconSize; y++)
                        Marshal.Copy(px, y * IconSize * 4, IntPtr.Add(data.Scan0, y * data.Stride), IconSize * 4);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                return bmp.GetHicon();
            }
        }
    }

    /// <summary>
    /// “按下 / 拖动 / 短点击”判定状态机（纯逻辑，不依赖窗口，可独立测试）。
    /// 规则：
    ///  - 移动超过阈值即判定为拖动，并且在本次按压期间一直保持拖动态，
    ///    所以“拖走再拖回原点松手”也不会被误判成点击；
    ///  - 只有“没拖动 + 位移小于阈值 + 按住时间短”三者同时满足才是短点击。
    /// </summary>
    internal sealed class DragClickTracker
    {
        private readonly double _dragThreshold;
        private readonly long _shortClickMaxMs;

        private bool _isPressed;
        private bool _hasDragged;
        private Point _pressCursor;
        private Point _pressWindow;
        private long _pressTimeMs;

        public DragClickTracker(double dragThreshold, long shortClickMaxMs)
        {
            _dragThreshold = dragThreshold;
            _shortClickMaxMs = shortClickMaxMs;
        }

        public bool IsPressed { get { return _isPressed; } }
        public bool IsDragging { get { return _isPressed && _hasDragged; } }

        /// <summary>记录按下瞬间：鼠标屏幕坐标与窗口位置（同一坐标系，DIP）。</summary>
        public void Press(Point cursorScreen, Point windowPosition, long nowMs)
        {
            _isPressed = true;
            _hasDragged = false;
            _pressCursor = cursorScreen;
            _pressWindow = windowPosition;
            _pressTimeMs = nowMs;
        }

        /// <summary>鼠标移动。返回 true 表示已进入拖动态，并给出窗口应移动到的目标位置。</summary>
        public bool Move(Point cursorScreen, out double targetLeft, out double targetTop)
        {
            targetLeft = _pressWindow.X;
            targetTop = _pressWindow.Y;
            if (!_isPressed)
                return false;

            double dx = cursorScreen.X - _pressCursor.X;
            double dy = cursorScreen.Y - _pressCursor.Y;

            if (!_hasDragged)
            {
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist < _dragThreshold)
                    return false;
                _hasDragged = true;
            }

            targetLeft = _pressWindow.X + dx;
            targetTop = _pressWindow.Y + dy;
            return true;
        }

        /// <summary>松开。返回 true 表示这是一次有效的短点击（没拖动 + 按住时间短）。</summary>
        public bool Release(Point cursorScreen, long nowMs)
        {
            if (!_isPressed)
                return false;

            bool wasDragging = _hasDragged;
            long heldMs = nowMs - _pressTimeMs;
            Cancel();

            if (wasDragging)
                return false;

            double dx = cursorScreen.X - _pressCursor.X;
            double dy = cursorScreen.Y - _pressCursor.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            return dist < _dragThreshold && heldMs <= _shortClickMaxMs;
        }

        /// <summary>取消本次按压（例如失去鼠标捕获），不触发点击。</summary>
        public void Cancel()
        {
            _isPressed = false;
            _hasDragged = false;
        }
    }

    /// <summary>逐像素透明显示控件：只有角色不透明像素响应鼠标，透明背景直接穿透。</summary>
    internal sealed class PetSpriteView : FrameworkElement
    {
        /// <summary>透明度高于此值的像素才算“点在角色身上”。</summary>
        internal const byte HitAlphaThreshold = 20;
        private PetFrame _currentFrame;

        public PetSpriteView()
        {
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        }

        public void SetFrame(PetFrame frame)
        {
            _currentFrame = frame;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_currentFrame == null)
                return;
            drawingContext.DrawImage(_currentFrame.Bitmap, new Rect(0, 0, ActualWidth, ActualHeight));
        }

        protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
        {
            if (_currentFrame == null || ActualWidth <= 0 || ActualHeight <= 0)
                return null;

            Point pt = hitTestParameters.HitPoint;
            if (_currentFrame.IsOpaqueAt(pt.X / ActualWidth, pt.Y / ActualHeight, HitAlphaThreshold))
                return new PointHitTestResult(this, pt);

            return null;
        }
    }

    /// <summary>
    /// 桌宠主窗口：待机循环 + 按住拖动 + 短点击挥手一次。
    /// 鼠标在窗口消息层直接处理（桌宠类程序的经典做法），逐像素判断是否点在角色身上。
    /// </summary>
    public sealed class PetWindow : Window
    {
        private const string IdleKey = "idle";
        private const string WaveKey = "wave";

        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int WM_CANCELMODE = 0x001F;
        private const int WM_CAPTURECHANGED = 0x0215;
        private const int MK_LBUTTON = 0x0001;
        private const int MA_NOACTIVATE = 3;

        private readonly Dictionary<string, ActionClip> _clips = new Dictionary<string, ActionClip>();
        private readonly PetSpriteView _spriteView = new PetSpriteView();
        private readonly DispatcherTimer _animTimer = new DispatcherTimer(DispatcherPriority.Render);
        private readonly DragClickTracker _tracker = new DragClickTracker(PetSettings.DragThresholdDip, PetSettings.ShortClickMaxMs);
        private readonly ContextMenu _contextMenu;

        private ActionClip _currentClip;
        private int _currentFrameIndex;

        // 角色不透明内容相对窗口四边的留白（DIP）
        private Thickness _contentMargin;
        private Rect _dragBounds;

        private WinForms.NotifyIcon _trayIcon;
        private IntPtr _trayIconHandle = IntPtr.Zero;

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public PetWindow(string framesRootDir)
        {
            Title = "桌面宠物";
            Width = PetSettings.DisplayWidth;
            Height = PetSettings.DisplayHeight;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            UseLayoutRounding = true;
            Cursor = Cursors.Hand;

            Content = _spriteView;

            // 第一版只加载「待机」和「挥手」
            _clips[IdleKey] = PetAssetLoader.LoadClip(Path.Combine(framesRootDir, "待机"), PetSettings.IdleFrameIntervalMs, true);
            _clips[WaveKey] = PetAssetLoader.LoadClip(Path.Combine(framesRootDir, "挥手"), PetSettings.WaveFrameIntervalMs, false);
            ComputeContentMargin();
            _contextMenu = BuildContextMenu();
            InitTrayIcon();

            // 初始化阶段产生的大量临时解码位图立即回收，避免常驻内存虚高
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _animTimer.Tick += OnAnimationTick;
            Loaded += OnWindowLoaded;
            Closing += OnWindowClosing;

            ResetToDefaultPosition();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HwndSource source = (HwndSource)PresentationSource.FromVisual(this);
            if (source != null)
                source.AddHook(WindowProc);
        }

        // ---------------- 素材与几何 ----------------

        private void ComputeContentMargin()
        {
            Int32Rect bounds = PetAssetLoader.GetContentBounds(_clips.Values);
            PetFrame frame = _clips[IdleKey].Frames[0];
            if (bounds.Width <= 0 || bounds.Height <= 0 || frame.MaskWidth <= 0 || frame.MaskHeight <= 0)
            {
                _contentMargin = new Thickness();
                return;
            }

            double sx = Width / frame.MaskWidth;
            double sy = Height / frame.MaskHeight;
            _contentMargin = new Thickness(
                bounds.X * sx,
                bounds.Y * sy,
                (frame.MaskWidth - bounds.X - bounds.Width) * sx,
                (frame.MaskHeight - bounds.Y - bounds.Height) * sy);
        }

        /// <summary>角色可见部分（不含透明留白）在屏幕上的矩形。</summary>
        private Rect CharacterRect(double windowLeft, double windowTop)
        {
            return new Rect(
                windowLeft + _contentMargin.Left,
                windowTop + _contentMargin.Top,
                Math.Max(1.0, Width - _contentMargin.Left - _contentMargin.Right),
                Math.Max(1.0, Height - _contentMargin.Top - _contentMargin.Bottom));
        }

        // ---------------- 动画 ----------------

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            PlayClip(IdleKey);
        }

        private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _animTimer.Stop();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (_trayIconHandle != IntPtr.Zero)
            {
                DestroyIcon(_trayIconHandle);
                _trayIconHandle = IntPtr.Zero;
            }
        }

        private void PlayClip(string key)
        {
            ActionClip clip;
            if (!_clips.TryGetValue(key, out clip) || clip.Frames.Count == 0)
                return;

            _currentClip = clip;
            _currentFrameIndex = 0;
            _spriteView.SetFrame(clip.Frames[0]);

            _animTimer.Stop();
            _animTimer.Interval = TimeSpan.FromMilliseconds(clip.FrameIntervalMs);
            _animTimer.Start();
        }

        private void OnAnimationTick(object sender, EventArgs e)
        {
            if (_currentClip == null || _currentClip.Frames.Count == 0)
                return;

            _currentFrameIndex++;
            if (_currentFrameIndex >= _currentClip.Frames.Count)
            {
                if (_currentClip.Loop)
                {
                    _currentFrameIndex = 0;
                }
                else
                {
                    // 挥手只播一遍，播完回到待机
                    PlayClip(IdleKey);
                    return;
                }
            }
            _spriteView.SetFrame(_currentClip.Frames[_currentFrameIndex]);
        }

        private void TriggerWaveOnce()
        {
            if (_currentClip != null && _currentClip.Key == WaveKey)
                return;
            PlayClip(WaveKey);
        }

        // ---------------- 鼠标消息：拖动 / 短点击 / 右键菜单 ----------------

        private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case WM_MOUSEACTIVATE:
                    // 点击桌宠时不激活窗口、不抢键盘焦点：
                    // 用户正在打字的窗口不会被打断，第一次点击也不会因窗口激活而变慢。
                    handled = true;
                    return (IntPtr)MA_NOACTIVATE;

                case WM_LBUTTONDOWN:
                    {
                        int x = LowWord(lParam), y = HighWord(lParam);
                        if (IsOnCharacter(x, y))
                        {
                            handled = true;
                            _dragBounds = GetDragBoundsInDip();
                            _tracker.Press(ClientToScreenDip(x, y), new Point(Left, Top), PetClock.NowMs);
                            SetCapture(hwnd);
                        }
                        break;
                    }

                case WM_MOUSEMOVE:
                    {
                        if (!_tracker.IsPressed)
                            break;

                        handled = true;
                        if ((wParam.ToInt64() & MK_LBUTTON) == 0)
                        {
                            // 按键已经松开却没收到松开消息（极少见）：按取消处理，绝不触发点击
                            CancelPress();
                            break;
                        }

                        double left, top;
                        if (_tracker.Move(ClientToScreenDip(LowWord(lParam), HighWord(lParam)), out left, out top))
                        {
                            ClampCharacterInto(_dragBounds, ref left, ref top);
                            Left = left;
                            Top = top;
                            Cursor = Cursors.SizeAll;
                        }
                        break;
                    }

                case WM_LBUTTONUP:
                    {
                        if (!_tracker.IsPressed)
                            break;

                        handled = true;
                        bool wasDragging = _tracker.IsDragging;
                        bool isShortClick = _tracker.Release(ClientToScreenDip(LowWord(lParam), HighWord(lParam)), PetClock.NowMs);
                        EndPointerVisuals();
                        ReleaseCapture();

                        if (wasDragging)
                        {
                            // 拖动结束：保证角色完整留在某一块屏幕的工作区内，绝不丢失
                            EnsureInsideNearestWorkArea();
                        }
                        if (isShortClick)
                        {
                            TriggerWaveOnce();
                        }
                        break;
                    }

                case WM_RBUTTONUP:
                    {
                        if (_tracker.IsPressed)
                            break;

                        int x = LowWord(lParam), y = HighWord(lParam);
                        if (IsOnCharacter(x, y))
                        {
                            handled = true;
                            OpenContextMenu(x, y);
                        }
                        break;
                    }

                case WM_CANCELMODE:
                case WM_CAPTURECHANGED:
                    {
                        // 鼠标捕获被系统或别的窗口拿走：取消本次按压，不触发点击
                        if (_tracker.IsPressed)
                        {
                            CancelPress();
                            EnsureInsideNearestWorkArea();
                        }
                        break;
                    }
            }
            return IntPtr.Zero;
        }

        private static int LowWord(IntPtr value)
        {
            return (short)(value.ToInt64() & 0xFFFF);
        }

        private static int HighWord(IntPtr value)
        {
            return (short)((value.ToInt64() >> 16) & 0xFFFF);
        }

        /// <summary>鼠标消息里的坐标是物理像素，换算成与窗口 Left/Top 一致的屏幕逻辑坐标（DIP）。</summary>
        private Point ClientToScreenDip(int clientPxX, int clientPxY)
        {
            double sx, sy;
            GetDpiScale(out sx, out sy);
            return new Point(Left + clientPxX / sx, Top + clientPxY / sy);
        }

        private bool IsOnCharacter(int clientPxX, int clientPxY)
        {
            if (_currentClip == null || _currentFrameIndex >= _currentClip.Frames.Count || ActualWidth <= 0 || ActualHeight <= 0)
                return false;

            PetFrame frame = _currentClip.Frames[_currentFrameIndex];

            double sx, sy;
            GetDpiScale(out sx, out sy);
            return frame.IsOpaqueAt((clientPxX / sx) / ActualWidth, (clientPxY / sy) / ActualHeight, PetSpriteView.HitAlphaThreshold);
        }

        private void CancelPress()
        {
            _tracker.Cancel();
            EndPointerVisuals();
        }

        private void EndPointerVisuals()
        {
            Cursor = Cursors.Hand;
        }

        private void OpenContextMenu(int clientPxX, int clientPxY)
        {
            double sx, sy;
            GetDpiScale(out sx, out sy);
            _contextMenu.PlacementTarget = this;
            _contextMenu.Placement = PlacementMode.Relative;
            _contextMenu.HorizontalOffset = clientPxX / sx;
            _contextMenu.VerticalOffset = clientPxY / sy;
            _contextMenu.IsOpen = true;
        }

        // ---------------- 位置约束 ----------------

        private void GetDpiScale(out double scaleX, out double scaleY)
        {
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                Matrix m = source.CompositionTarget.TransformToDevice;
                scaleX = m.M11 > 0 ? m.M11 : 1.0;
                scaleY = m.M22 > 0 ? m.M22 : 1.0;
                return;
            }
            scaleX = 1.0;
            scaleY = 1.0;
        }

        private Rect ToDipRect(Drawing.Rectangle physical, double scaleX, double scaleY)
        {
            return new Rect(physical.Left / scaleX, physical.Top / scaleY, physical.Width / scaleX, physical.Height / scaleY);
        }

        /// <summary>拖动范围：所有显示器工作区的外接矩形（DIP）。</summary>
        private Rect GetDragBoundsInDip()
        {
            double sx, sy;
            GetDpiScale(out sx, out sy);

            double left = double.PositiveInfinity, top = double.PositiveInfinity;
            double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
            foreach (WinForms.Screen screen in WinForms.Screen.AllScreens)
            {
                Rect wa = ToDipRect(screen.WorkingArea, sx, sy);
                left = Math.Min(left, wa.Left);
                top = Math.Min(top, wa.Top);
                right = Math.Max(right, wa.Right);
                bottom = Math.Max(bottom, wa.Bottom);
            }

            if (double.IsInfinity(left) || double.IsInfinity(top) || double.IsInfinity(right) || double.IsInfinity(bottom))
            {
                return new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                    SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            }

            return new Rect(new Point(left, top), new Point(right, bottom));
        }

        /// <summary>让角色可见部分完整落在 bounds 内。</summary>
        private void ClampCharacterInto(Rect bounds, ref double left, ref double top)
        {
            double minLeft = bounds.Left - _contentMargin.Left;
            double maxLeft = bounds.Right - Width + _contentMargin.Right;
            double minTop = bounds.Top - _contentMargin.Top;
            double maxTop = bounds.Bottom - Height + _contentMargin.Bottom;

            if (left < minLeft) left = minLeft;
            if (left > maxLeft) left = maxLeft;
            if (top < minTop) top = minTop;
            if (top > maxTop) top = maxTop;
        }

        /// <summary>松手后：若角色没有完整落在任何一块屏幕工作区内，就收进重叠最多（或最近）的那块。</summary>
        private void EnsureInsideNearestWorkArea()
        {
            double sx, sy;
            GetDpiScale(out sx, out sy);

            Rect character = CharacterRect(Left, Top);
            Point characterCenter = character.TopLeft + new Vector(character.Width / 2, character.Height / 2);

            WinForms.Screen bestByOverlap = null;
            double bestOverlap = 0;
            WinForms.Screen bestByDistance = null;
            double bestDistance = double.PositiveInfinity;

            foreach (WinForms.Screen screen in WinForms.Screen.AllScreens)
            {
                Rect wa = ToDipRect(screen.WorkingArea, sx, sy);
                Rect intersection = Rect.Intersect(character, wa);
                double overlap = intersection.IsEmpty ? 0 : intersection.Width * intersection.Height;
                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    bestByOverlap = screen;
                }

                Point waCenter = new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
                double distance = (characterCenter - waCenter).Length;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestByDistance = screen;
                }
            }

            WinForms.Screen target = bestByOverlap ?? bestByDistance;
            if (target == null)
                return;

            Rect workArea = ToDipRect(target.WorkingArea, sx, sy);
            double left = Left, top = Top;
            ClampCharacterInto(workArea, ref left, ref top);
            if (left != Left || top != Top)
            {
                Left = left;
                Top = top;
            }
        }

        /// <summary>默认位置：主屏幕右下角，角色“站在”任务栏上方。</summary>
        private void ResetToDefaultPosition()
        {
            Rect workArea = SystemParameters.WorkArea;
            const double RightGap = 24.0;
            double left = workArea.Right - Width + _contentMargin.Right - RightGap;
            double top = workArea.Bottom - Height + _contentMargin.Bottom;
            ClampCharacterInto(workArea, ref left, ref top);
            Left = left;
            Top = top;
        }

        // ---------------- 右键菜单与托盘 ----------------

        private ContextMenu BuildContextMenu()
        {
            var menu = new ContextMenu();

            var resetItem = new MenuItem { Header = "回到默认位置（右下角）" };
            resetItem.Click += (s, e) => ResetToDefaultPosition();

            var exitItem = new MenuItem { Header = "退出桌宠" };
            exitItem.Click += (s, e) => Close();

            menu.Items.Add(resetItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(exitItem);
            return menu;
        }

        private void InitTrayIcon()
        {
            _trayIconHandle = PetAssetLoader.CreateTrayIconHandle(
                _clips[IdleKey].Frames[0],
                PetAssetLoader.GetContentBounds(_clips.Values));

            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "桌面宠物（右键可退出）",
                Visible = true,
                Icon = _trayIconHandle != IntPtr.Zero
                    ? Drawing.Icon.FromHandle(_trayIconHandle)
                    : Drawing.SystemIcons.Application
            };

            var trayMenu = new WinForms.ContextMenuStrip();
            var resetItem = new WinForms.ToolStripMenuItem("回到默认位置（右下角）");
            resetItem.Click += (s, e) => ResetToDefaultPosition();
            var exitItem = new WinForms.ToolStripMenuItem("退出桌宠");
            exitItem.Click += (s, e) => Close();

            trayMenu.Items.Add(resetItem);
            trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            trayMenu.Items.Add(exitItem);
            _trayIcon.ContextMenuStrip = trayMenu;
        }
    }

    public static class Program
    {
        private const string FramesFolderName = "透明PNG动作帧";
        private const string SingleInstanceMutexName = "Local\\DesktopPet_V1_SingleInstance_Mutex";

        [STAThread]
        public static void Main()
        {
            // 逐像素透明的小窗口用软件渲染更稳：不依赖显卡驱动，远程桌面/老显卡上不会出现黑底，
            // 实测内存也比 GPU 渲染少约 90MB。
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

            bool createdNew;
            using (var mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show(
                        "桌宠已经在运行啦。\n可以在桌面上找到角色，或右键点击任务栏右下角的托盘图标进行操作。",
                        "桌面宠物", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                string framesRoot = ResolveFramesRoot();
                if (framesRoot == null)
                {
                    MessageBox.Show(
                        "未找到「" + FramesFolderName + "」文件夹（里面需要有「待机」和「挥手」）。\n请把程序放回素材合集文件夹内再运行。",
                        "找不到桌宠素材", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    app.Run(new PetWindow(framesRoot));
                }
                catch (Exception ex)
                {
                    MessageBox.Show("启动桌宠失败：\n" + ex.Message, "桌面宠物错误",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        /// <summary>依次尝试：程序所在目录 → 上一级目录（即素材合集根目录）。</summary>
        private static string ResolveFramesRoot()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(exeDir, FramesFolderName),
                Path.GetFullPath(Path.Combine(exeDir, "..", FramesFolderName))
            };

            foreach (string path in candidates)
            {
                if (Directory.Exists(Path.Combine(path, "待机")) && Directory.Exists(Path.Combine(path, "挥手")))
                    return path;
            }
            return null;
        }
    }
}
