using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace DesktopPet
{
    /// <summary>
    /// 可调参数：想改大小、速度、判定手感，只需改这里，然后运行「编译桌宠.bat」重新生成。
    /// </summary>
    internal static class PetSettings
    {
        /// <summary>窗口显示尺寸：100% 这一档的大小（逻辑像素 DIP，保持 1199:1312 原图比例；角色本体约 190x258）。
        /// 平时调大小用右键菜单「大小」；改这里改的是 100% 的基准。</summary>
        public const double DisplayWidth = 300.0;
        public const double DisplayHeight = 328.0;

        /// <summary>右键菜单「大小」里的档位（百分比）。100 就是上面的基准尺寸。</summary>
        public static readonly int[] SizePercentOptions = { 50, 70, 100, 125, 150 };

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
        public const int BlinkFrameIntervalMs = 100;
        public const int WaveFrameIntervalMs = 120;
        public const int TalkFrameIntervalMs = 130;
        public const int JumpFrameIntervalMs = 110;
        public const int TurnFrameIntervalMs = 120;
        public const int SleepFrameIntervalMs = 240;
        public const int LookFrameIntervalMs = 170;
        public const int YawnFrameIntervalMs = 170;
        public const int HugFrameIntervalMs = 170;
        public const int PeekFrameIntervalMs = 80;

        /// <summary>待机时，两次眨眼之间相隔的时间在这个范围内随机（毫秒）。</summary>
        public const int BlinkMinIntervalMs = 8000;
        public const int BlinkMaxIntervalMs = 15000;

        /// <summary>自动动作：上一个动作结束后，隔这么久（随机）自动播放一个动作（毫秒）。</summary>
        public const int AutoActionMinDelayMs = 10000;
        public const int AutoActionMaxDelayMs = 30000;

        /// <summary>自动睡觉：至少这么久没有操作桌宠，才可能自动睡着（毫秒）。</summary>
        public const int AutoSleepUserIdleMs = 120000;

        /// <summary>到了自动动作的时间点时，改成睡觉的概率（百分比）；其余情况在随机动作里挑。</summary>
        public const int AutoSleepChancePercent = 15;

        /// <summary>自动睡着后，隔这么久（随机）自己醒来（毫秒）。</summary>
        public const int AutoSleepMinDurationMs = 15000;
        public const int AutoSleepMaxDurationMs = 30000;

        /// <summary>启动后分批加载其余动作时，每加载一帧停顿的时间（毫秒），让动画不被卡住。</summary>
        public const int LoadSliceIntervalMs = 20;
    }

    /// <summary>应用内统一时钟（毫秒）。</summary>
    internal static class PetClock
    {
        private static readonly Stopwatch Stopwatch = Stopwatch.StartNew();

        public static long NowMs { get { return Stopwatch.ElapsedMilliseconds; } }
    }

    /// <summary>
    /// 运行记录（诊断用）：只有设置了环境变量 DESKTOPPET_TRACE（值为一个文件路径）时才写日志，
    /// 平时运行完全不产生任何文件。用来核对动作切换的帧顺序和时间。
    /// </summary>
    internal static class PetTrace
    {
        private static readonly string FilePath = Environment.GetEnvironmentVariable("DESKTOPPET_TRACE");

        public static void Log(string message)
        {
            if (string.IsNullOrEmpty(FilePath))
                return;
            try
            {
                File.AppendAllText(FilePath, PetClock.NowMs + "\t" + message + Environment.NewLine);
            }
            catch
            {
                // 诊断日志写不进去就算了，不影响桌宠运行
            }
        }
    }

    /// <summary>动作的行为类型。</summary>
    internal enum ActionBehavior
    {
        /// <summary>待机：一直循环。</summary>
        Idle,
        /// <summary>眨眼：只在待机时插入播放一次，播完接着待机。</summary>
        Blink,
        /// <summary>挥手 / 说话 / 开心跳跃 / 转圈 / 左右张望 / 打哈欠 / 求抱抱：播一遍，播完回到待机。</summary>
        OneShot,
        /// <summary>侧边探头：播一遍，播完回到待机。角色贴在画布右边缘、被边缘切掉一半，
        /// 所以播放期间窗口贴着屏幕右边缘，播完回到原来的位置（见 PetAnimator 的 PeekStarted / PeekFinished）。</summary>
        Peek,
        /// <summary>坐着睡觉：一直循环，左键点击后醒来回到待机。</summary>
        SleepLoop
    }

    /// <summary>一组动作的定义。</summary>
    internal sealed class ActionDef
    {
        public readonly string Key;
        /// <summary>素材文件夹名（在「透明PNG动作帧」下）。</summary>
        public readonly string FolderName;
        /// <summary>右键菜单里显示的名字；为 null 表示不出现在菜单里。</summary>
        public readonly string DisplayName;
        public readonly int FrameIntervalMs;
        public readonly ActionBehavior Behavior;

        public ActionDef(string key, string folderName, string displayName, int frameIntervalMs, ActionBehavior behavior)
        {
            Key = key;
            FolderName = folderName;
            DisplayName = displayName;
            FrameIntervalMs = frameIntervalMs;
            Behavior = behavior;
        }
    }

    /// <summary>全部十一组动作。数组顺序就是加载顺序和右键菜单的顺序：待机和眨眼启动时就要用，排在最前。</summary>
    internal static class PetActions
    {
        public static readonly ActionDef Idle = new ActionDef("idle", "待机", null, PetSettings.IdleFrameIntervalMs, ActionBehavior.Idle);
        public static readonly ActionDef Blink = new ActionDef("blink", "眨眼", null, PetSettings.BlinkFrameIntervalMs, ActionBehavior.Blink);
        public static readonly ActionDef Wave = new ActionDef("wave", "挥手", null, PetSettings.WaveFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Talk = new ActionDef("talk", "说话", "说话", PetSettings.TalkFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Jump = new ActionDef("jump", "开心跳跃", "开心跳跃", PetSettings.JumpFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Turn = new ActionDef("turn", "转圈", "转圈", PetSettings.TurnFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Look = new ActionDef("look", "左右张望", "左右张望", PetSettings.LookFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Yawn = new ActionDef("yawn", "打哈欠", "打哈欠", PetSettings.YawnFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Hug = new ActionDef("hug", "求抱抱", "求抱抱", PetSettings.HugFrameIntervalMs, ActionBehavior.OneShot);
        public static readonly ActionDef Peek = new ActionDef("peek", "侧边探头", "侧边探头", PetSettings.PeekFrameIntervalMs, ActionBehavior.Peek);
        public static readonly ActionDef Sleep = new ActionDef("sleep", "坐着睡觉", "坐着睡觉", PetSettings.SleepFrameIntervalMs, ActionBehavior.SleepLoop);

        public static readonly ActionDef[] All = { Idle, Blink, Wave, Talk, Jump, Turn, Look, Yawn, Hug, Peek, Sleep };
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

    /// <summary>一组已加载的动作：定义 + 按文件名顺序排列的帧。</summary>
    internal sealed class ActionClip
    {
        public readonly ActionDef Def;
        public readonly List<PetFrame> Frames;

        public ActionClip(ActionDef def, List<PetFrame> frames)
        {
            Def = def;
            Frames = frames;
        }
    }

    /// <summary>素材加载：PNG 解码、相同图片复用、噪点清理、缩放缓存。</summary>
    internal sealed class PetAssetLoader
    {
        // 素材里很多帧是同一张图（比如各动作的首尾都是同一个站立姿势），
        // 相同的图片只解码、缩放一次，内存大约减半。
        // 键：散图用「file:文件内容的哈希」，素材包用「zip:包内文件名」。
        private readonly Dictionary<string, PetFrame> _frameCache = new Dictionary<string, PetFrame>();

        public int UniqueFrameCount { get { return _frameCache.Count; } }

        /// <summary>列出一个动作文件夹里的全部 PNG 文件，按文件名顺序。</summary>
        public static List<string> ListFrameFiles(string actionFolder)
        {
            if (!Directory.Exists(actionFolder))
                throw new DirectoryNotFoundException("找不到动作素材文件夹：\n" + actionFolder);

            List<string> files = Directory.GetFiles(actionFolder, "*.png")
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (files.Count == 0)
                throw new FileNotFoundException("动作文件夹内没有 PNG 图片：\n" + actionFolder);

            return files;
        }

        /// <summary>加载一个 PNG 文件；和之前加载过的某个文件内容完全相同时直接复用同一帧。</summary>
        public PetFrame LoadFile(string filePath)
        {
            string hash;
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(filePath))
            {
                hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }

            PetFrame frame;
            if (_frameCache.TryGetValue("file:" + hash, out frame))
                return frame;

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                frame = BuildFrame(fs);
            }
            _frameCache.Add("file:" + hash, frame);
            return frame;
        }

        /// <summary>
        /// 从素材包（zip）里加载一张图。素材包里相同的图片只存了一份，
        /// 动作清单里多次引用同一个文件时，这里直接复用。
        /// </summary>
        public PetFrame LoadZipEntry(string zipPath, string entryName)
        {
            string key = "zip:" + entryName;
            PetFrame frame;
            if (_frameCache.TryGetValue(key, out frame))
                return frame;

            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                ZipArchiveEntry entry = zip.GetEntry(entryName);
                if (entry == null)
                    throw new FileNotFoundException("素材包里缺少图片：" + entryName);

                // 先完整读到内存里，解码器需要一个可以随机定位的流
                using (var memory = new MemoryStream())
                {
                    using (Stream stream = entry.Open())
                    {
                        stream.CopyTo(memory);
                    }
                    memory.Position = 0;
                    frame = BuildFrame(memory);
                }
            }

            _frameCache.Add(key, frame);
            return frame;
        }

        /// <summary>素材包里的动作清单文件名。</summary>
        public const string ManifestEntryName = "actions.txt";

        /// <summary>
        /// 读取素材包里的动作清单 actions.txt。每行一组动作：“动作标识 | 帧1, 帧2, ...”，
        /// 以 # 开头的行是说明，空行忽略。
        /// </summary>
        public static Dictionary<string, List<string>> ReadManifest(ZipArchive zip)
        {
            ZipArchiveEntry entry = zip.GetEntry(ManifestEntryName);
            if (entry == null)
                throw new FileNotFoundException("素材包里缺少动作清单 " + ManifestEntryName);

            var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8, true))
            {
                string line;
                int lineNo = 0;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    string text = line.Trim();
                    if (text.Length == 0 || text[0] == '#')
                        continue;

                    int bar = text.IndexOf('|');
                    if (bar <= 0)
                        throw new InvalidDataException(ManifestEntryName + " 第 " + lineNo + " 行格式不对（应为“动作标识 | 帧, 帧, ...”）：" + text);

                    string key = text.Substring(0, bar).Trim();
                    List<string> names = text.Substring(bar + 1)
                        .Split(',')
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    if (names.Count == 0)
                        throw new InvalidDataException(ManifestEntryName + " 第 " + lineNo + " 行没有列出帧文件：" + text);

                    result[key] = names;
                }
            }
            return result;
        }

        /// <summary>一组帧里不透明内容的包围盒（遮罩像素坐标）。</summary>
        public static Int32Rect GetContentBounds(IEnumerable<PetFrame> frames)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            foreach (PetFrame frame in frames)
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
        private static PetFrame BuildFrame(Stream pngStream)
        {
            FormatConvertedBitmap premultiplied = new FormatConvertedBitmap(
                DecodePng(pngStream), PixelFormats.Pbgra32, null, 0);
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

            // 遮罩用一半分辨率就够了：和窗口显示大小相当，省内存
            int maskW = Math.Max(1, dstW / 2);
            int maskH = Math.Max(1, dstH / 2);
            byte[] alphaMask = new byte[maskW * maskH];
            for (int y = 0; y < maskH; y++)
            {
                int srcRow = Math.Min(dstH - 1, y * 2) * dstW;
                int dstRow = y * maskW;
                for (int x = 0; x < maskW; x++)
                    alphaMask[dstRow + x] = pixels[(srcRow + Math.Min(dstW - 1, x * 2)) * 4 + 3];
            }

            return new PetFrame(frameBitmap, maskW, maskH, alphaMask);
        }

        private static BitmapSource DecodePng(Stream stream)
        {
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames[0];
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
    /// 动作状态机（纯逻辑，不依赖窗口，可独立测试）。窗口每播完一帧调用一次 Advance。
    ///
    /// 规则：
    ///  - 待机一直循环。上一个眨眼（或任何一个动作）结束 8~15 秒（随机）后眨一次眼。时间到了就在当前
    ///    待机帧播完时开始（最多晚 160 毫秒）：屏幕上是站立姿势就直接闭眼，否则先回到站立姿势再闭眼。
    ///    眨眼只在待机里出现，不会打断别的动作。
    ///  - 自动动作：上一个动作结束后 10~30 秒（随机），从挥手 / 说话 / 开心跳跃 / 转圈 / 左右张望 / 打哈欠 /
    ///    求抱抱 / 侧边探头里随机挑一个播放，不会连续两次是同一个。播一遍，播完回到待机，并重新开始计时。
    ///  - 自动睡觉：到了自动动作的时间点时，如果用户至少 2 分钟没有操作桌宠，有 15% 的概率改成坐着睡觉；
    ///    睡 15~30 秒（随机）后自己醒来回到待机，左键短点击也能立即唤醒。
    ///  - 用户按住角色（拖动或点击）或菜单开着的时候，不开始任何自动动作（Advance 的 allowAutomatic
    ///    为 false），也不自动醒来；拖动或菜单操作结束后，自动动作从那一刻重新计时。
    ///  - 手动选的动作优先：说话 / 跳跃 / 转圈 / 左右张望 / 打哈欠 / 求抱抱 / 侧边探头是菜单里选的，
    ///    播放期间短点击不响应，免得把动作拦腰切断；自动播放的这些动作期间短点击，则立即换一个点击动作。
    ///  - 侧边探头：角色贴在画布右边缘，所以一开始就通知窗口（PeekStarted）贴到屏幕右边缘；
    ///    无论因为什么结束（播完、被点、被顶替、被拖走）都先通知窗口（PeekFinished），再回到待机或播别的动作。
    ///  - 坐着睡觉（自动或手动）：左键短点击后醒来回到待机，这次点击不播动作。
    ///  - 左键短点击：从点击动作（挥手 / 说话 / 开心跳跃 / 转圈 / 左右张望 / 打哈欠 / 求抱抱，都是原地播一遍的）
    ///    里随机挑一个播放，不和最近播过的那个相同。点击播出来的动作还没完又点一下，会立刻换成另一个。
    /// </summary>
    internal sealed class PetAnimator
    {
        private const long Never = long.MaxValue / 4;

        /// <summary>自动动作只在这些里挑（素材还没加载好的会自动跳过）。</summary>
        private static readonly ActionDef[] AutoActionCandidates =
        {
            PetActions.Wave, PetActions.Talk, PetActions.Jump, PetActions.Turn,
            PetActions.Look, PetActions.Yawn, PetActions.Hug, PetActions.Peek
        };

        /// <summary>左键短点击只在这些里挑：都是原地播一遍的动作。侧边探头（会挪窗口）和坐着睡觉不算点击的反应。</summary>
        private static readonly ActionDef[] ClickActionCandidates =
        {
            PetActions.Wave, PetActions.Talk, PetActions.Jump, PetActions.Turn,
            PetActions.Look, PetActions.Yawn, PetActions.Hug
        };

        private readonly IDictionary<string, ActionClip> _clips;
        private readonly Func<double> _random;
        private readonly long _blinkMinMs;
        private readonly long _blinkMaxMs;
        private readonly long _autoActionMinMs;
        private readonly long _autoActionMaxMs;
        private readonly long _autoSleepUserIdleMs;
        private readonly int _autoSleepChancePercent;
        private readonly long _autoWakeMinMs;
        private readonly long _autoWakeMaxMs;

        private ActionClip _clip;
        private int _index;
        private long _nextBlinkAtMs = Never;
        private long _nextAutoActionAtMs = Never;
        private long _lastUserActivityMs;
        private long _autoWakeAtMs = Never;
        private bool _autoSleeping;

        /// <summary>当前这个“播一遍”的动作是自动播放的（不是用户选的）。</summary>
        private bool _autoStartedAction;

        /// <summary>当前这个动作是左键点击播出来的（不是自动播放的，也不是菜单里选的）。</summary>
        private bool _clickStartedAction;

        /// <summary>最近一次开始的动作（不管是怎么开始的），自动挑选时不再挑它。</summary>
        private string _lastActionKey;

        /// <summary>显示的帧变化时触发（参数：动作、帧序号）。</summary>
        public event Action<ActionClip, int> FrameChanged;

        /// <summary>自动行为发生时触发，参数是说明文字（"auto\t动作标识" 或 "auto-wake"）。只用于诊断记录。</summary>
        public event Action<string> AutomaticTransition;

        /// <summary>侧边探头开始时触发，在显示第 0 帧之前。窗口借这一刻记住自己的位置并贴到屏幕右边缘。</summary>
        public event Action PeekStarted;

        /// <summary>
        /// 侧边探头不再继续时触发，参数是原因。窗口借这一刻回到原来的位置，然后才显示别的画面。
        /// 原因：ended = 播完了；clicked = 被左键点击打断；replaced = 被菜单里选的别的动作顶替；
        /// dragged = 被拖动打断（窗口不回原位）；reset = 用户选了「回到默认位置」（窗口不回原位）。
        /// </summary>
        public event Action<string> PeekFinished;

        /// <summary>只有待机和眨眼，没有自动动作。</summary>
        public PetAnimator(IDictionary<string, ActionClip> clips, Func<double> random, long blinkMinMs, long blinkMaxMs)
            : this(clips, random, blinkMinMs, blinkMaxMs, Never, Never, Never, 0, Never, Never)
        {
        }

        /// <param name="autoActionMinMs">自动动作：上一个动作结束后最少隔多久。</param>
        /// <param name="autoActionMaxMs">自动动作：最多隔多久。</param>
        /// <param name="autoSleepUserIdleMs">至少多久没操作桌宠才可能自动睡着。</param>
        /// <param name="autoSleepChancePercent">到了自动动作的时间点时改成睡觉的概率（百分比）。</param>
        /// <param name="autoWakeMinMs">自动睡着后最少睡多久。</param>
        /// <param name="autoWakeMaxMs">自动睡着后最多睡多久。</param>
        public PetAnimator(IDictionary<string, ActionClip> clips, Func<double> random,
            long blinkMinMs, long blinkMaxMs,
            long autoActionMinMs, long autoActionMaxMs,
            long autoSleepUserIdleMs, int autoSleepChancePercent,
            long autoWakeMinMs, long autoWakeMaxMs)
        {
            _clips = clips;
            _random = random;
            _blinkMinMs = blinkMinMs;
            _blinkMaxMs = blinkMaxMs;
            _autoActionMinMs = autoActionMinMs;
            _autoActionMaxMs = autoActionMaxMs;
            _autoSleepUserIdleMs = autoSleepUserIdleMs;
            _autoSleepChancePercent = autoSleepChancePercent;
            _autoWakeMinMs = autoWakeMinMs;
            _autoWakeMaxMs = autoWakeMaxMs;
        }

        public ActionClip CurrentClip { get { return _clip; } }
        public int CurrentIndex { get { return _index; } }
        public PetFrame CurrentFrame { get { return _clip.Frames[_index]; } }
        public int CurrentFrameIntervalMs { get { return _clip.Def.FrameIntervalMs; } }
        public bool IsSleeping { get { return _clip != null && _clip.Def.Behavior == ActionBehavior.SleepLoop; } }

        /// <summary>正在自动睡着（会自己醒来）；菜单里选的睡觉不算。</summary>
        public bool IsAutoSleeping { get { return _autoSleeping; } }

        /// <summary>正在侧边探头（不管是怎么开始的）。</summary>
        public bool IsPeeking { get { return _clip != null && _clip.Def.Behavior == ActionBehavior.Peek; } }

        /// <summary>当前动作是自动播放的（不是用户选的）。</summary>
        public bool IsAutoAction { get { return _autoStartedAction || _autoSleeping; } }

        public bool IsActionReady(string key)
        {
            ActionClip clip;
            return _clips.TryGetValue(key, out clip) && clip.Frames.Count > 0;
        }

        /// <summary>开始播放：进入待机。</summary>
        public void Start(long nowMs)
        {
            _clip = RequireClip(PetActions.Idle);
            _index = 0;
            _autoStartedAction = false;
            _clickStartedAction = false;
            _lastUserActivityMs = nowMs;
            ScheduleNextBlink(nowMs);
            ScheduleNextAutoAction(nowMs);
            RaiseFrameChanged();
        }

        /// <summary>当前帧播完了一个帧间隔，决定下一帧显示什么。</summary>
        public void Advance(long nowMs)
        {
            Advance(nowMs, true);
        }

        /// <summary>当前帧播完了一个帧间隔，决定下一帧显示什么。
        /// allowAutomatic 为 false 时（用户正按着角色，或菜单开着）：不开始眨眼和自动动作，也不自动醒来。</summary>
        public void Advance(long nowMs, bool allowAutomatic)
        {
            ActionDef def = _clip.Def;

            if (def.Behavior == ActionBehavior.Blink)
            {
                if (_index + 1 < _clip.Frames.Count)
                {
                    _index++;
                    RaiseFrameChanged();
                    return;
                }

                // 眨眼结束。自动动作的时间刚好到了就直接接上（眨眼最后一帧和动作第一帧是同一张站立姿势）；
                // 否则最后一帧如果就是待机的站立姿势，就直接接着播待机第 1 帧
                PetFrame shown = CurrentFrame;
                ActionClip idle = RequireClip(PetActions.Idle);
                if (allowAutomatic && TryStartAutoAction(nowMs))
                    return;
                _clip = idle;
                _index = ReferenceEquals(shown, idle.Frames[0]) && idle.Frames.Count > 1 ? 1 : 0;
                ScheduleNextBlink(nowMs);
                RaiseFrameChanged();
                return;
            }

            if (def.Behavior == ActionBehavior.Idle)
            {
                // 先看自动动作，再看眨眼。都只会在待机里发生。当前帧播完时检查，
                // 所以实际开始时间比预定时间最多晚一个待机帧间隔（160 毫秒）。
                if (allowAutomatic && TryStartAutoAction(nowMs))
                    return;

                ActionClip blink;
                if (allowAutomatic && nowMs >= _nextBlinkAtMs && _clips.TryGetValue(PetActions.Blink.Key, out blink) && blink.Frames.Count > 0)
                {
                    PetFrame shown = CurrentFrame;
                    _clip = blink;
                    _autoStartedAction = false;
                    _clickStartedAction = false;
                    // 屏幕上已经是站立姿势（和眨眼第 0 帧是同一张图）时，跳过第 0 帧直接开始闭眼；
                    // 否则先显示第 0 帧（站立姿势），再开始闭眼
                    _index = ReferenceEquals(shown, blink.Frames[0]) ? 1 : 0;
                    if (_index >= blink.Frames.Count)
                        _index = 0;
                    RaiseFrameChanged();
                    return;
                }

                _index = (_index + 1) % _clip.Frames.Count;
                RaiseFrameChanged();
                return;
            }

            if (def.Behavior == ActionBehavior.OneShot)
            {
                if (_index + 1 < _clip.Frames.Count)
                {
                    _index++;
                    RaiseFrameChanged();
                    return;
                }
                ReturnToIdle(nowMs);
                return;
            }

            // 侧边探头：和播一遍的动作一样，只是先通知窗口回去，再显示待机
            if (def.Behavior == ActionBehavior.Peek)
            {
                if (_index + 1 < _clip.Frames.Count)
                {
                    _index++;
                    RaiseFrameChanged();
                    return;
                }
                RaisePeekFinished("ended");
                ReturnToIdle(nowMs);
                return;
            }

            // 坐着睡觉：自动睡着的睡够了就自己醒来（左键点击随时能叫醒）；菜单里选的一直循环
            if (_autoSleeping && allowAutomatic && nowMs >= _autoWakeAtMs)
            {
                RaiseAutomaticTransition("auto-wake");
                ReturnToIdle(nowMs);
                return;
            }

            _index = (_index + 1) % _clip.Frames.Count;
            RaiseFrameChanged();
        }

        /// <summary>自动动作的时间到了，就在此刻开始一个（调用方保证现在处在待机、或眨眼刚结束）。返回是否开始了。</summary>
        private bool TryStartAutoAction(long nowMs)
        {
            if (nowMs < _nextAutoActionAtMs)
                return false;

            ActionClip choice;
            bool sleep = false;
            ActionClip sleepClip;
            if (_lastActionKey != PetActions.Sleep.Key
                && nowMs - _lastUserActivityMs >= _autoSleepUserIdleMs
                && _clips.TryGetValue(PetActions.Sleep.Key, out sleepClip) && sleepClip.Frames.Count > 0
                && _random() * 100.0 < _autoSleepChancePercent)
            {
                // 用户很久没碰桌宠了：有小概率改成睡一觉
                choice = sleepClip;
                sleep = true;
            }
            else
            {
                List<ActionClip> candidates = SelectCandidates(AutoActionCandidates, _lastActionKey);
                if (candidates.Count == 0)
                {
                    // 能播的动作还没加载好：过一会儿再看
                    ScheduleNextAutoAction(nowMs);
                    return false;
                }
                int pick = (int)Math.Floor(_random() * candidates.Count);
                if (pick >= candidates.Count)
                    pick = candidates.Count - 1;
                choice = candidates[pick];
            }

            _clip = choice;
            _index = 0;
            _autoStartedAction = !sleep;
            _clickStartedAction = false;
            _autoSleeping = sleep;
            _lastActionKey = choice.Def.Key;
            if (sleep)
                _autoWakeAtMs = nowMs + _autoWakeMinMs + (long)Math.Round(_random() * (_autoWakeMaxMs - _autoWakeMinMs));
            if (choice.Def.Behavior == ActionBehavior.Peek)
                RaisePeekStarted();
            RaiseAutomaticTransition("auto\t" + choice.Def.Key);
            RaiseFrameChanged();
            return true;
        }

        /// <summary>左键短点击。返回 true 表示状态机对此做出了反应。</summary>
        public bool HandleShortClick(long nowMs)
        {
            if (_clip == null)
                return false;

            NoteUserActivity(nowMs);
            ActionBehavior behavior = _clip.Def.Behavior;
            if (behavior == ActionBehavior.SleepLoop)
            {
                // 醒来回到待机，这次点击不播动作
                ReturnToIdle(nowMs);
                return true;
            }

            // 菜单里选的动作不拦腰切断。自动播放的、和上一次点击播出来的，都可以被新的点击换掉
            bool chosenByHand = !_autoStartedAction && !_clickStartedAction;
            if (chosenByHand && behavior != ActionBehavior.Idle && behavior != ActionBehavior.Blink)
                return false;

            ActionClip choice = PickClickAction();
            if (choice == null)
                return false;       // 能对点击做出反应的动作还没加载好

            if (behavior == ActionBehavior.Peek)
                RaisePeekFinished("clicked");     // 自动探头被点：窗口先回原位，再在那儿播动作
            StartClip(choice, true);
            return true;
        }

        /// <summary>
        /// 给左键点击挑一个动作：在点击动作里随机挑一个已经加载好的，不挑最近刚播过的那个。
        /// 一个都挑不出时（素材还没加载好，或者只有刚播过的那个）就退一步，在点击动作里挑第一个能播的。
        /// </summary>
        private ActionClip PickClickAction()
        {
            List<ActionClip> candidates = SelectCandidates(ClickActionCandidates, _lastActionKey);
            if (candidates.Count == 0)
                candidates = SelectCandidates(ClickActionCandidates, null);
            if (candidates.Count == 0)
                return null;

            int pick = (int)Math.Floor(_random() * candidates.Count);
            if (pick >= candidates.Count)
                pick = candidates.Count - 1;
            return candidates[pick];
        }

        /// <summary>候选动作里已经加载好的那些；exceptKey 不为 null 时去掉它。</summary>
        private List<ActionClip> SelectCandidates(ActionDef[] defs, string exceptKey)
        {
            var candidates = new List<ActionClip>();
            foreach (ActionDef def in defs)
            {
                ActionClip clip;
                if (def.Key != exceptKey && _clips.TryGetValue(def.Key, out clip) && clip.Frames.Count > 0)
                    candidates.Add(clip);
            }
            return candidates;
        }

        /// <summary>从菜单选择一个动作（说话 / 开心跳跃 / 转圈 / 左右张望 / 打哈欠 / 求抱抱 / 侧边探头 / 坐着睡觉）。</summary>
        public bool PlayAction(string key, long nowMs)
        {
            ActionClip clip;
            if (key == null || !_clips.TryGetValue(key, out clip)
                || clip.Def.DisplayName == null || clip.Frames.Count == 0)
                return false;

            NoteUserActivity(nowMs);
            if (IsPeeking && clip.Def.Behavior != ActionBehavior.Peek)
                RaisePeekFinished("replaced");    // 先回到原位，再播新选的动作
            StartClip(clip);
            return true;
        }

        /// <summary>用户碰了桌宠（按住、点击、右键）：接下来一段时间里不会自动睡着。</summary>
        public void NoteUserActivity(long nowMs)
        {
            _lastUserActivityMs = nowMs;
        }

        /// <summary>用户的一次操作结束了（松开左键、关掉菜单）：自动动作从这一刻重新计时，避免刚操作完就自己动。</summary>
        public void NoteInteractionEnded(long nowMs)
        {
            ScheduleNextAutoAction(nowMs);
        }

        /// <summary>开始一个动作的第 0 帧。菜单里选的不是自动的；左键点击播出来的另外记一笔，好让它也能被下一次点击换掉。</summary>
        private void StartClip(ActionClip clip, bool byClick = false)
        {
            _clip = clip;
            _index = 0;
            _autoStartedAction = false;
            _clickStartedAction = byClick;
            _autoSleeping = false;      // 菜单里选的睡觉没有自动醒来
            _autoWakeAtMs = Never;
            _lastActionKey = clip.Def.Key;
            if (clip.Def.Behavior == ActionBehavior.Peek)
                RaisePeekStarted();
            RaiseFrameChanged();
        }

        /// <summary>回到待机第 0 帧，并重新安排下一次眨眼和下一个自动动作。</summary>
        private void ReturnToIdle(long nowMs)
        {
            _clip = RequireClip(PetActions.Idle);
            _index = 0;
            _autoStartedAction = false;
            _clickStartedAction = false;
            _autoSleeping = false;
            _autoWakeAtMs = Never;
            ScheduleNextBlink(nowMs);
            ScheduleNextAutoAction(nowMs);
            RaiseFrameChanged();
        }

        /// <summary>让进行中的侧边探头立刻结束并回到待机（拖动、「回到默认位置」时用）。没在探头时什么都不做。</summary>
        public void AbandonPeek(long nowMs, string reason)
        {
            if (!IsPeeking)
                return;
            RaisePeekFinished(reason);
            ReturnToIdle(nowMs);
        }

        private void RaisePeekStarted()
        {
            Action handler = PeekStarted;
            if (handler != null)
                handler();
        }

        private void RaisePeekFinished(string reason)
        {
            Action<string> handler = PeekFinished;
            if (handler != null)
                handler(reason);
        }

        private void ScheduleNextBlink(long nowMs)
        {
            double span = _blinkMaxMs - _blinkMinMs;
            _nextBlinkAtMs = nowMs + _blinkMinMs + (long)Math.Round(_random() * span);
        }

        private void ScheduleNextAutoAction(long nowMs)
        {
            if (_autoActionMaxMs >= Never)
            {
                _nextAutoActionAtMs = long.MaxValue;
                return;
            }
            _nextAutoActionAtMs = nowMs + _autoActionMinMs + (long)Math.Round(_random() * (_autoActionMaxMs - _autoActionMinMs));
        }

        private ActionClip RequireClip(ActionDef def)
        {
            ActionClip clip;
            if (!_clips.TryGetValue(def.Key, out clip) || clip.Frames.Count == 0)
                throw new InvalidOperationException("动作素材没有加载：" + def.FolderName);
            return clip;
        }

        private void RaiseFrameChanged()
        {
            Action<ActionClip, int> handler = FrameChanged;
            if (handler != null)
                handler(_clip, _index);
        }

        private void RaiseAutomaticTransition(string what)
        {
            Action<string> handler = AutomaticTransition;
            if (handler != null)
                handler(what);
        }
    }

    /// <summary>
    /// 素材从哪里来。有两种摆放方式，程序启动时自动选择：
    ///  1. 素材包：一个「桌宠素材包.zip」，里面每张不同的图只存一份，
    ///     由 actions.txt 写明每个动作按什么顺序引用哪些图（重复的帧不重复存）；
    ///  2. 散图文件夹：原来的「透明PNG动作帧」文件夹，每组动作一个子文件夹，
    ///     按文件名顺序播放（程序会自动识别内容相同的图片，只加载一份）。
    ///     后来加的动作包只要也有一个「透明PNG动作帧」文件夹、放在素材目录或它的子文件夹里，同样认。
    /// </summary>
    internal static class PetAssets
    {
        public const string PackageFileName = "桌宠素材包.zip";
        public const string LooseFolderName = "透明PNG动作帧";

        /// <summary>
        /// 依次在 baseDir 和它的上一级目录里找素材：先找素材包，再找散图文件夹。
        /// 返回素材所在的目录，找不到返回 null。
        /// </summary>
        public static string FindAssetsRoot(string baseDir, out bool usePackage)
        {
            string[] candidates =
            {
                baseDir,
                Path.GetFullPath(Path.Combine(baseDir, ".."))
            };

            foreach (string dir in candidates)
            {
                if (File.Exists(Path.Combine(dir, PackageFileName)))
                {
                    usePackage = true;
                    return dir;
                }
            }

            foreach (string dir in candidates)
            {
                if (PetActions.All.All(def => FindLooseFolder(dir, def) != null))
                {
                    usePackage = false;
                    return dir;
                }
            }

            usePackage = false;
            return null;
        }

        /// <summary>
        /// 散图模式下某组动作的文件夹。先看素材目录里的「透明PNG动作帧」下面有没有；没有的话，再看素材目录
        /// 里其它文件夹下面的「透明PNG动作帧」（后来加的动作包，放在素材目录或它的子文件夹里都认）。
        /// 都没有返回 null。
        /// </summary>
        public static string FindLooseFolder(string assetsRoot, ActionDef def)
        {
            foreach (string root in EnumerateLooseRoots(assetsRoot))
            {
                string folder = Path.Combine(root, def.FolderName);
                if (Directory.Exists(folder))
                    return folder;
            }
            return null;
        }

        /// <summary>散图模式下，一组动作的全部 PNG 文件（按文件名顺序）。找不到这组动作时抛出异常，由启动代码提示用户。</summary>
        public static List<string> ListLooseFrameFiles(string assetsRoot, ActionDef def)
        {
            string folder = FindLooseFolder(assetsRoot, def);
            if (folder == null)
                throw new DirectoryNotFoundException(
                    "找不到动作「" + def.FolderName + "」的素材文件夹（应放在一个「" + LooseFolderName + "」文件夹下面）");
            return PetAssetLoader.ListFrameFiles(folder);
        }

        /// <summary>素材目录里所有「透明PNG动作帧」文件夹：素材目录自己的排最前，然后是各层子文件夹里的。</summary>
        private static IEnumerable<string> EnumerateLooseRoots(string assetsRoot)
        {
            string own = Path.Combine(assetsRoot, LooseFolderName);
            if (Directory.Exists(own))
                yield return own;

            foreach (string sub in SortedSubdirectories(assetsRoot))
            {
                foreach (string candidate in EnumeratePacksUnder(sub, 2))
                    yield return candidate;
            }
        }

        /// <summary>dir 自己和它下面 depth 层子文件夹里的「透明PNG动作帧」。</summary>
        private static IEnumerable<string> EnumeratePacksUnder(string dir, int depth)
        {
            string candidate = Path.Combine(dir, LooseFolderName);
            if (Directory.Exists(candidate))
                yield return candidate;
            if (depth <= 1)
                yield break;
            foreach (string sub in SortedSubdirectories(dir))
            {
                foreach (string deeper in EnumeratePacksUnder(sub, depth - 1))
                    yield return deeper;
            }
        }

        private static List<string> SortedSubdirectories(string dir)
        {
            try
            {
                if (!Directory.Exists(dir))
                    return new List<string>();
                return Directory.GetDirectories(dir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (IOException)
            {
                return new List<string>();
            }
            catch (UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// 为每组动作准备按播放顺序排列的帧加载器，调用一次得到一帧。
        /// 素材不完整时抛出异常，由启动代码提示用户。
        /// </summary>
        public static Dictionary<string, List<Func<PetFrame>>> BuildFrameLoaders(
            string assetsRoot, bool usePackage, PetAssetLoader loader)
        {
            var result = new Dictionary<string, List<Func<PetFrame>>>();

            if (usePackage)
            {
                string zipPath = Path.Combine(assetsRoot, PackageFileName);
                using (ZipArchive zip = ZipFile.OpenRead(zipPath))
                {
                    var entryNames = new HashSet<string>(
                        zip.Entries.Select(entry => entry.FullName), StringComparer.OrdinalIgnoreCase);
                    Dictionary<string, List<string>> manifest = PetAssetLoader.ReadManifest(zip);

                    foreach (ActionDef def in PetActions.All)
                    {
                        List<string> names;
                            if (!manifest.TryGetValue(def.Key, out names))
                                throw new FileNotFoundException(
                                    "素材包的动作清单里没有「" + def.FolderName + "」这一组。\n这份素材包可能是旧版的，请换用和这个程序配套的素材包。");

                        var loaders = new List<Func<PetFrame>>(names.Count);
                        foreach (string name in names)
                        {
                            if (!entryNames.Contains(name))
                                throw new FileNotFoundException("素材包里缺少图片：" + name);

                            string entryName = name;
                            loaders.Add(() => loader.LoadZipEntry(zipPath, entryName));
                        }
                        result[def.Key] = loaders;
                    }
                }
            }
            else
            {
                foreach (ActionDef def in PetActions.All)
                {
                    var loaders = new List<Func<PetFrame>>();
                    foreach (string path in ListLooseFrameFiles(assetsRoot, def))
                    {
                        string filePath = path;
                        loaders.Add(() => loader.LoadFile(filePath));
                    }
                    result[def.Key] = loaders;
                }
            }

            return result;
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

    /// <summary>
    /// 大小换档的纯计算（不碰窗口）：各档的窗口尺寸、脚底中心、贴边、换档后的位置。单位都是 DIP。
    /// 单独成类，是为了能在不创建窗口的测试里逐项验证。
    /// </summary>
    internal static class PetSizing
    {
        /// <summary>某一档的窗口尺寸：宽和高乘同一个系数，各自四舍五入到整像素（误差不到 1 像素，看不出拉伸）。</summary>
        public static Size WindowSizeFor(int percent)
        {
            double factor = percent / 100.0;
            return new Size(Math.Round(PetSettings.DisplayWidth * factor), Math.Round(PetSettings.DisplayHeight * factor));
        }

        /// <summary>是不是「大小」菜单里的档位。</summary>
        public static bool IsSizeOption(int percent)
        {
            return Array.IndexOf(PetSettings.SizePercentOptions, percent) >= 0;
        }

        /// <summary>角色站立时，脚底中心相对窗口左上角的位置。contentMargin 是站立轮廓到窗口四边的留白。</summary>
        public static Point FeetCentre(Thickness contentMargin, Size window)
        {
            return new Point(
                contentMargin.Left + (window.Width - contentMargin.Left - contentMargin.Right) / 2.0,
                window.Height - contentMargin.Bottom);
        }

        /// <summary>让角色站立时的可见部分完整落在 bounds 内。</summary>
        public static void ClampInto(Rect bounds, Thickness contentMargin, Size window, ref double left, ref double top)
        {
            double minLeft = bounds.Left - contentMargin.Left;
            double maxLeft = bounds.Right - window.Width + contentMargin.Right;
            double minTop = bounds.Top - contentMargin.Top;
            double maxTop = bounds.Bottom - window.Height + contentMargin.Bottom;

            if (left < minLeft) left = minLeft;
            if (left > maxLeft) left = maxLeft;
            if (top < minTop) top = minTop;
            if (top > maxTop) top = maxTop;
        }

        /// <summary>
        /// 换档后的窗口位置：让脚底中心还停在 feetScreen（屏幕坐标），再收进 bounds。返回新窗口左上角的位置。
        /// </summary>
        public static Point PositionKeepingFeet(Point feetScreen, Thickness contentMargin, Size window, Rect bounds)
        {
            Point feet = FeetCentre(contentMargin, window);
            double left = feetScreen.X - feet.X;
            double top = feetScreen.Y - feet.Y;
            ClampInto(bounds, contentMargin, window, ref left, ref top);
            return new Point(left, top);
        }
    }

    /// <summary>
    /// 记住用户的选择（目前只有「大小」）。存在当前用户的 LocalApplicationData\DesktopPet\settings.txt 里，
    /// 不放在程序文件夹：程序文件夹可能只读，也会被整个拷给别人。文件只有一行，例如「size=70」。
    /// 文件不存在、内容读不懂、或不是菜单里的档位，都按 100% 处理；写不进去也不影响这次使用。
    /// 环境变量 DESKTOPPET_SETTINGS 可以指定另一个文件（测试时用它，免得动到用户真正的选择）。
    /// </summary>
    internal static class PetUserSettings
    {
        private const string EnvironmentOverride = "DESKTOPPET_SETTINGS";
        private const string FolderName = "DesktopPet";
        private const string FileName = "settings.txt";

        /// <summary>设置文件的完整路径。</summary>
        public static string FilePath
        {
            get
            {
                string overridden = Environment.GetEnvironmentVariable(EnvironmentOverride);
                if (!string.IsNullOrEmpty(overridden))
                    return overridden;
                return Path.Combine(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName),
                    FileName);
            }
        }

        /// <summary>上次选的档位；没有记录或记录无效时为 100。</summary>
        public static int LoadSizePercent()
        {
            try
            {
                string path = FilePath;
                if (File.Exists(path))
                    return ParseSizePercent(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception)
            {
                // 读不了就当没设置过
            }
            return 100;
        }

        /// <summary>从设置文件的内容里读档位：每行「名字=值」，只认 size；# 或 ; 开头的行是注释。</summary>
        public static int ParseSizePercent(string text)
        {
            if (text == null)
                return 100;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0 || !string.Equals(line.Substring(0, eq).Trim(), "size", StringComparison.OrdinalIgnoreCase))
                    continue;
                int percent;
                if (int.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out percent)
                    && PetSizing.IsSizeOption(percent))
                    return percent;
            }
            return 100;
        }

        /// <summary>记住档位。失败时静默：下次启动回到 100%，这次使用不受影响。</summary>
        public static void SaveSizePercent(int percent)
        {
            try
            {
                string path = FilePath;
                string folder = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(folder))
                    Directory.CreateDirectory(folder);
                File.WriteAllText(path, "size=" + percent + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 存不下就算了
            }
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
    /// 帧时钟：精确到毫秒的“该换下一帧了”通知。
    ///
    /// WPF 自带的 DispatcherTimer 实际只能精确到约 15.6 毫秒：110 毫秒一帧的动作会被拖成 125 毫秒，
    /// 而且每帧长短不一。这里改用一个后台线程等待 Windows 的高精度定时器
    /// （Windows 10 1803 以上都有），到点后把回调交给界面线程；老系统没有高精度定时器时退回普通定时器。
    /// </summary>
    internal sealed class PetFrameClock : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period, IntPtr completionRoutine, IntPtr argument, bool resume);

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);

        private const uint Synchronize = 0x00100000;
        private const uint ModifyState = 0x00000002;
        private const uint HighResolution = 0x00000002;

        /// <summary>可以用来等待的定时器句柄。</summary>
        private sealed class TimerHandle : WaitHandle
        {
            public TimerHandle(SafeWaitHandle handle) { SafeWaitHandle = handle; }
        }

        private readonly Dispatcher _dispatcher;
        private readonly Action _tick;
        private readonly TimerHandle _timer;
        private readonly AutoResetEvent _wakeup = new AutoResetEvent(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Thread _thread;
        private readonly bool _raisedTimerResolution;

        // 这两个值在界面线程和后台线程之间传递
        private volatile int _version;      // 每安排一次就加一；带着旧编号的到点通知会被丢弃
        private long _dueMs;                // 下一帧到点的时刻（_clock 的毫秒数）
        private volatile bool _disposed;

        /// <param name="tick">到点时在界面线程上调用的回调。</param>
        public PetFrameClock(Dispatcher dispatcher, Action tick)
        {
            _dispatcher = dispatcher;
            _tick = tick;

            // 不带“手动复位”：一次等待结束时定时器自动回到未触发状态。
            // （ResetEvent 对定时器不起作用，手动复位的定时器触发后会一直处于已触发状态。）
            SafeWaitHandle handle = CreateWaitableTimerEx(IntPtr.Zero, null, HighResolution, Synchronize | ModifyState);
            if (handle == null || handle.IsInvalid)
            {
                // 老系统没有高精度定时器：用普通定时器，并把本进程的计时精度提到 1 毫秒
                handle = CreateWaitableTimerEx(IntPtr.Zero, null, 0, Synchronize | ModifyState);
                if (handle == null || handle.IsInvalid)
                    throw new InvalidOperationException("无法创建定时器。");
                timeBeginPeriod(1);
                _raisedTimerResolution = true;
            }

            _timer = new TimerHandle(handle);
            _thread = new Thread(Run) { IsBackground = true, Name = "PetFrameClock" };
            _thread.Start();
        }

        /// <summary>多少毫秒后换下一帧。再次调用会取代之前的安排。</summary>
        public void Schedule(int delayMs)
        {
            if (_disposed)
                return;
            _dueMs = _clock.ElapsedMilliseconds + Math.Max(0, delayMs);
            _version++;
            _wakeup.Set();
        }

        // 后台线程的主循环。触发过的定时器不再等待（它不会自己复位），
        // 发完通知后只等界面线程的下一次安排；重新安排时 SetWaitableTimer 会让定时器回到未触发状态。
        private void Run()
        {
            var handles = new WaitHandle[] { _timer, _wakeup };
            while (!_disposed)
            {
                // 等界面线程安排下一帧
                _wakeup.WaitOne();

                while (!_disposed)
                {
                    int version = _version;
                    long remaining = Thread.VolatileRead(ref _dueMs) - _clock.ElapsedMilliseconds;
                    if (remaining <= 0)
                    {
                        Dispatch(version);
                        break;
                    }

                    long dueTime = -remaining * 10000;     // 负数 = 从现在起多久之后，单位 100 纳秒
                    if (!SetWaitableTimer(_timer.SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                    {
                        // 极少见：定时器设不上。用普通等待顶替，动画不会停
                        _wakeup.WaitOne((int)Math.Min(remaining, 500));
                        if (_disposed)
                            return;
                        if (_version == version)
                        {
                            Dispatch(version);
                            break;
                        }
                        continue;
                    }

                    // 到点之前只等两件事：定时器到点，或者界面线程重新安排了（关闭程序时也会被叫醒）
                    if (WaitHandle.WaitAny(handles) == 0)
                    {
                        if (_disposed)
                            return;
                        Dispatch(version);
                        break;
                    }
                    // 被重新安排或叫醒：回到循环开头，按新的安排重新设定定时器
                }
            }
        }

        /// <summary>把到点通知交给界面线程。如果交给界面线程之前又被重新安排过，这一份就作废。</summary>
        private void Dispatch(int version)
        {
            try
            {
                // 用普通优先级而不是渲染优先级：右键菜单弹出之后，渲染优先级的处理会被拖慢，
                // 换帧就不准时了；换帧本身只是记下“现在显示哪一帧”，真正的绘制在紧接着的渲染里完成。
                _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    if (version == _version)
                        _tick();
                }));
            }
            catch (Exception)
            {
                // 窗口正在关闭时，界面线程可能已经停了
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _wakeup.Set();
            if (!_thread.Join(1000))
                return;                 // 线程还没退出就不动它的句柄，免得它在用的时候被释放
            if (_raisedTimerResolution)
                timeEndPeriod(1);
            _timer.Dispose();
            _wakeup.Dispose();
        }
    }

    /// <summary>
    /// 桌宠主窗口。
    /// 鼠标在窗口消息层直接处理（桌宠类程序的经典做法），逐像素判断是否点在角色身上。
    /// </summary>
    public sealed class PetWindow : Window
    {
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_RBUTTONUP = 0x0205;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int WM_CANCELMODE = 0x001F;
        private const int WM_CAPTURECHANGED = 0x0215;
        private const int WM_DISPLAYCHANGE = 0x007E;   // 分辩率或显示器数量变化
        private const int MK_LBUTTON = 0x0001;
        private const int MA_NOACTIVATE = 3;
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMonitorInfo
        {
            public int cbSize;
            public NativeRect rcMonitor;
            public NativeRect rcWork;
            public uint dwFlags;
        }

        private readonly Dictionary<string, ActionClip> _clips = new Dictionary<string, ActionClip>();
        // 每组动作的帧加载器，按播放顺序排列；调用一次得到一帧（相同的图片会复用同一帧）
        private readonly Dictionary<string, List<Func<PetFrame>>> _frameLoaders;
        private readonly Dictionary<string, List<PetFrame>> _loadingFrames = new Dictionary<string, List<PetFrame>>();
        private readonly Dictionary<string, MenuItem> _actionMenuItems = new Dictionary<string, MenuItem>();
        private readonly Dictionary<string, WinForms.ToolStripMenuItem> _trayActionItems = new Dictionary<string, WinForms.ToolStripMenuItem>();
        // 「大小」子菜单里的五个档位项（右键菜单 / 托盘菜单），换档时更新勾选。_sizePercent 是当前档位，100 = 基准尺寸
        private readonly List<MenuItem> _sizeMenuItems = new List<MenuItem>();
        private readonly List<WinForms.ToolStripMenuItem> _traySizeItems = new List<WinForms.ToolStripMenuItem>();
        private int _sizePercent;
        private readonly Queue<KeyValuePair<ActionDef, Func<PetFrame>>> _loadQueue = new Queue<KeyValuePair<ActionDef, Func<PetFrame>>>();
        private readonly Random _random = new Random();

        private readonly PetSpriteView _spriteView = new PetSpriteView();
        private readonly PetAssetLoader _loader = new PetAssetLoader();
        private readonly PetFrameClock _frameClock;
        private readonly DispatcherTimer _loadTimer = new DispatcherTimer(DispatcherPriority.Background);
        private readonly DragClickTracker _tracker = new DragClickTracker(PetSettings.DragThresholdDip, PetSettings.ShortClickMaxMs);
        private readonly PetAnimator _animator;
        private readonly ContextMenu _contextMenu;

        private bool _allClipsLoaded;

        // 角色站立时，不透明内容相对窗口四边的留白（DIP）
        private Thickness _contentMargin;
        private Rect _dragBounds;

        /// <summary>此刻打开着的菜单数量（右键菜单、托盘菜单）。菜单开着的时候不开始自动动作。</summary>
        private int _openMenus;

        // 侧边探头期间：记住探头前的位置，播完回去
        private bool _peekActive;
        private double _peekSavedLeft, _peekSavedTop;
        private bool _peekFeetReady;
        private double _peekFeetBottom;

        // 换档时固定住的脚底中心（屏幕 DIP）和换档后窗口的位置：窗口没被挪动时，再换档沿用同一个点，位置不会漂
        private bool _sizeFeetKnown;
        private Point _sizeFeetScreen;
        private double _sizeAnchorLeft, _sizeAnchorTop;

        private WinForms.NotifyIcon _trayIcon;
        private IntPtr _trayIconHandle = IntPtr.Zero;

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

        /// <param name="assetsRoot">素材所在目录（素材包或「透明PNG动作帧」文件夹的上一级）</param>
        /// <param name="usePackage">true = 从素材包（zip）读取；false = 从散图文件夹读取</param>
        public PetWindow(string assetsRoot, bool usePackage)
        {
            Title = "桌面宠物";
            // 先读上次选的档位，再定窗口尺寸：后面的角色留白、菜单、默认位置都按这个尺寸算
            _sizePercent = PetUserSettings.LoadSizePercent();
            Size startSize = PetSizing.WindowSizeFor(_sizePercent);
            Width = startSize.Width;
            Height = startSize.Height;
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

            // 列出各组动作的帧；待机和眨眼启动时马上要用，先同步加载
            PetTrace.Log("assets\t" + (usePackage ? "package" : "loose") + "\t" + assetsRoot);
            _frameLoaders = PetAssets.BuildFrameLoaders(assetsRoot, usePackage, _loader);
            LoadClipNow(PetActions.Idle);
            LoadClipNow(PetActions.Blink);

            _animator = new PetAnimator(_clips, _random.NextDouble,
                PetSettings.BlinkMinIntervalMs, PetSettings.BlinkMaxIntervalMs,
                PetSettings.AutoActionMinDelayMs, PetSettings.AutoActionMaxDelayMs,
                PetSettings.AutoSleepUserIdleMs, PetSettings.AutoSleepChancePercent,
                PetSettings.AutoSleepMinDurationMs, PetSettings.AutoSleepMaxDurationMs);
            _animator.FrameChanged += OnAnimatorFrameChanged;
            _animator.AutomaticTransition += PetTrace.Log;
            _animator.PeekStarted += OnPeekStarted;
            _animator.PeekFinished += OnPeekFinished;

            ComputeContentMargin();
            _contextMenu = BuildContextMenu();
            InitTrayIcon();
            EnqueueRemainingClips();

            // 初始化阶段产生的临时解码位图立即回收，避免常驻内存虚高
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            _frameClock = new PetFrameClock(Dispatcher, OnFrameClockTick);
            _loadTimer.Interval = TimeSpan.FromMilliseconds(PetSettings.LoadSliceIntervalMs);
            _loadTimer.Tick += LoadNextPending;
            Loaded += OnWindowLoaded;
            Closing += OnWindowClosing;

            ResetToDefaultPosition();
            PetTrace.Log("size\t" + _sizePercent + "\t" + (int)Width + "x" + (int)Height + "\tstartup\t" + Left + "\t" + Top);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HwndSource source = (HwndSource)PresentationSource.FromVisual(this);
            if (source != null)
                source.AddHook(WindowProc);
        }

        // ---------------- 素材加载 ----------------

        private void LoadClipNow(ActionDef def)
        {
            List<PetFrame> frames = _frameLoaders[def.Key].Select(load => load()).ToList();
            _clips[def.Key] = new ActionClip(def, frames);
        }

        /// <summary>其余动作排进队列，窗口显示出来之后一帧一帧地加载，启动不会被拖慢。</summary>
        private void EnqueueRemainingClips()
        {
            foreach (ActionDef def in PetActions.All)
            {
                if (_clips.ContainsKey(def.Key))
                    continue;
                foreach (Func<PetFrame> load in _frameLoaders[def.Key])
                    _loadQueue.Enqueue(new KeyValuePair<ActionDef, Func<PetFrame>>(def, load));
            }
        }

        private void LoadNextPending(object sender, EventArgs e)
        {
            if (_allClipsLoaded)
                return;
            if (_loadQueue.Count == 0)
            {
                _allClipsLoaded = true;
                _loadTimer.Stop();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                PetTrace.Log("loaded-all\tunique=" + _loader.UniqueFrameCount);
                return;
            }

            KeyValuePair<ActionDef, Func<PetFrame>> item = _loadQueue.Dequeue();
            ActionDef def = item.Key;
            try
            {
                List<PetFrame> frames;
                if (!_loadingFrames.TryGetValue(def.Key, out frames))
                {
                    frames = new List<PetFrame>();
                    _loadingFrames[def.Key] = frames;
                }
                frames.Add(item.Value());

                if (frames.Count == _frameLoaders[def.Key].Count)
                {
                    _clips[def.Key] = new ActionClip(def, frames);
                    PetTrace.Log("loaded\t" + def.Key + "\t" + frames.Count);
                    UpdateMenuEnabledState();
                }
            }
            catch (Exception ex)
            {
                // 某张图坏了：桌宠继续用已加载的动作，不让整个程序崩掉
                _allClipsLoaded = true;
                _loadTimer.Stop();
                _loadQueue.Clear();
                PetTrace.Log("load-error\t" + def.Key + "\t" + ex.Message);
                MessageBox.Show(
                    "动作「" + def.FolderName + "」有一张图片加载失败，这个动作暂时不能用。\n" + ex.Message,
                    "桌面宠物", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>角色站立时，不透明内容相对窗口四边的留白（DIP）。窗口尺寸变了（换档）之后必须重算。</summary>
        private void ComputeContentMargin()
        {
            ActionClip idle = _clips[PetActions.Idle.Key];
            PetFrame frame = idle.Frames[0];
            Int32Rect bounds = PetAssetLoader.GetContentBounds(idle.Frames);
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

        // ---------------- 动画 ----------------

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            DriveFrame(() => { _animator.Start(PetClock.NowMs); return true; });
            _loadTimer.Start();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }

        private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            PetTrace.Log("exit");
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _frameClock.Dispose();
            _loadTimer.Stop();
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

        // 这一帧开始显示的时刻。下一帧的计时从这里算起，
        // 处理这一帧花掉的时间不占帧长，动画才不会越播越慢。
        private long _frameShownMs;

        /// <summary>驱动一次状态机（换帧 / 跟进下一帧）。它如果换了帧，这一帧从“现在”开始计时。</summary>
        private bool DriveFrame(Func<bool> drive)
        {
            _frameShownMs = PetClock.NowMs;
            return drive();
        }

        private void OnAnimatorFrameChanged(ActionClip clip, int index)
        {
            _spriteView.SetFrame(clip.Frames[index]);
            PetTrace.Log("frame\t" + clip.Def.Key + "\t" + index);

            // 每组动作的帧间隔不同，换帧时按当前动作的间隔重新计时
            int remaining = clip.Def.FrameIntervalMs - (int)(PetClock.NowMs - _frameShownMs);
            _frameClock.Schedule(remaining);
        }

        /// <summary>帧时钟到点：当前帧播完了一个帧间隔，决定下一帧显示什么。
        /// 用户正按着角色（准备拖动或点击）、或者菜单开着的时候，不开始眨眼和自动动作，动画不会突然切换。</summary>
        private void OnFrameClockTick()
        {
            bool allowAutomatic = !_tracker.IsPressed && _openMenus == 0;
            DriveFrame(() => { _animator.Advance(PetClock.NowMs, allowAutomatic); return true; });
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
                            _animator.NoteUserActivity(PetClock.NowMs);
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
                            // 探头时开始拖动：探头到此为止（窗口不回原位），角色在这儿恢复站立、跟着鼠标走
                            if (_peekActive)
                                DriveFrame(() => { _animator.AbandonPeek(PetClock.NowMs, "dragged"); return true; });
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

                        // 这一次操作结束了：自动动作从现在重新计时，不会刚松手角色就自己动起来
                        _animator.NoteInteractionEnded(PetClock.NowMs);
                        if (wasDragging)
                        {
                            // 拖动结束：保证角色完整留在某一块屏幕的工作区内，绝不丢失
                            PetTrace.Log("drag-end");
                            EnsureInsideNearestWorkArea();
                        }
                        if (isShortClick)
                        {
                            bool wasSleeping = _animator.IsSleeping;
                            bool reacted = DriveFrame(() => _animator.HandleShortClick(PetClock.NowMs));
                            PetTrace.Log(reacted ? (wasSleeping ? "click\twake" : "click\t" + _animator.CurrentClip.Def.Key) : "click\tignored\t" + _animator.CurrentClip.Def.Key);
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
                            _animator.NoteUserActivity(PetClock.NowMs);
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

                case WM_DISPLAYCHANGE:
                    {
                        // 分辩率或显示器数量变了：屏幕的可用区域跟着变。角色本来就好好在屏幕里时什么都不做；
                        // 落到可用区域外才拉回来。
                        if (!_tracker.IsPressed)
                            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(EnsureInsideNearestWorkArea));
                        break;
                    }
            }
            return IntPtr.Zero;
        }

        /// <summary>任务栏显隐或挪了位置、锁屏后解锁，系统广播的是 WM_SETTINGCHANGE。这条消息在轮到本窗口的
        /// 窗口过程之前就已被 WPF 处理掉，所以改由 SystemEvents 转发过来。事件在别的线程上触发，切回界面线程再处理。</summary>
        private void OnUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            PetTrace.Log("pref-changed\t" + e.Category);
            if (_tracker.IsPressed)
                return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(EnsureInsideNearestWorkArea));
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
            if (_animator == null || _animator.CurrentClip == null || ActualWidth <= 0 || ActualHeight <= 0)
                return false;

            double sx, sy;
            GetDpiScale(out sx, out sy);
            PetFrame frame = _animator.CurrentFrame;
            return frame.IsOpaqueAt((clientPxX / sx) / ActualWidth, (clientPxY / sy) / ActualHeight, PetSpriteView.HitAlphaThreshold);
        }

        private void CancelPress()
        {
            _tracker.Cancel();
            EndPointerVisuals();
            _animator.NoteInteractionEnded(PetClock.NowMs);
        }

        private void EndPointerVisuals()
        {
            Cursor = Cursors.Hand;
        }

        private void OpenContextMenu(int clientPxX, int clientPxY)
        {
            UpdateMenuEnabledState();
            double sx, sy;
            GetDpiScale(out sx, out sy);

            // 菜单没打开时没有尺寸，先量一下它有多高
            _contextMenu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _contextMenu.Arrange(new Rect(_contextMenu.DesiredSize));
            double menuHeight = _contextMenu.DesiredSize.Height;

            Rect character = CharacterRect();
            Rect workArea;
            bool haveArea = TryGetNearestWorkArea(out workArea);
            _contextMenu.PlacementTarget = this;
            _contextMenu.PlacementRectangle = character;
            _contextMenu.HorizontalOffset = 0;

            // 以前是以鼠标点到的位置为左上角，正好盖住角色。现在以角色的可见部分为准：
            // 下方放得下就弹在下方；否则弹在上方，并多抬高一点，让「大小」子菜单也不盖住角色的头；
            // 两处都放不下才退回到鼠标点的位置。
            bool roomBelow = haveArea && Top + character.Bottom + MenuGap + menuHeight <= workArea.Bottom - 2;
            bool roomAbove = haveArea && Top + character.Top - SubmenuOverhang(menuHeight) - menuHeight >= workArea.Top + 2;
            if (roomBelow)
            {
                _contextMenu.Placement = PlacementMode.Bottom;
                _contextMenu.VerticalOffset = MenuGap;
            }
            else if (roomAbove)
            {
                _contextMenu.Placement = PlacementMode.Top;
                _contextMenu.VerticalOffset = -SubmenuOverhang(menuHeight);
            }
            else
            {
                _contextMenu.Placement = PlacementMode.Relative;
                _contextMenu.PlacementRectangle = Rect.Empty;
                _contextMenu.HorizontalOffset = clientPxX / sx;
                _contextMenu.VerticalOffset = clientPxY / sy;
            }
            _contextMenu.IsOpen = true;
        }

        /// <summary>右键菜单和角色之间留的空隙（DIP）。</summary>
        private const double MenuGap = 4.0;

        /// <summary>角色的可见部分在窗口里的位置（DIP，相对窗口左上角）。窗口的四周围是透明的，所以要把边距去掉。</summary>
        private Rect CharacterRect()
        {
            double width = Math.Max(0, ActualWidth - _contentMargin.Left - _contentMargin.Right);
            double height = Math.Max(0, ActualHeight - _contentMargin.Top - _contentMargin.Bottom);
            return new Rect(_contentMargin.Left, _contentMargin.Top, width, height);
        }

        /// <summary>子菜单（「大小」）在主菜单旁边弹出，下沿可能比主菜单还低。算出最多低出多少（另加空隙）：
        /// 菜单放到角色上方时要抬高这么多，子菜单才不会盖住角色的头。子菜单这时还没打开过，高度按它的项数估算。</summary>
        private double SubmenuOverhang(double menuHeight)
        {
            double overhang = 0;
            foreach (object entry in _contextMenu.Items)
            {
                var item = entry as MenuItem;
                if (item == null || item.Items.Count == 0 || item.ActualHeight <= 0)
                    continue;

                // 这一项在菜单里的真实位置（含菜单边框），量过以后才有
                double itemTop;
                try { itemTop = item.TransformToAncestor(_contextMenu).Transform(new Point(0, 0)).Y; }
                catch (InvalidOperationException) { continue; }

                overhang = Math.Max(overhang, itemTop + item.Items.Count * item.ActualHeight - menuHeight);
            }
            return Math.Max(0, overhang) + MenuGap;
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

        /// <summary>让角色站立时的可见部分完整落在 bounds 内。</summary>
        private void ClampCharacterInto(Rect bounds, ref double left, ref double top)
        {
            PetSizing.ClampInto(bounds, _contentMargin, new Size(Width, Height), ref left, ref top);
        }

        /// <summary>与窗口重叠最多（都不重叠时离得最近）的那块屏幕的工作区（DIP）。查不到时返回 false。</summary>
        private bool TryGetNearestWorkArea(out Rect workArea)
        {
            workArea = new Rect();
            double sx, sy;
            GetDpiScale(out sx, out sy);

            var monitorInfo = new NativeMonitorInfo();
            monitorInfo.cbSize = Marshal.SizeOf(typeof(NativeMonitorInfo));
            IntPtr monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref monitorInfo))
                return false;

            NativeRect work = monitorInfo.rcWork;
            workArea = ToDipRect(new Drawing.Rectangle(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top), sx, sy);
            return true;
        }

        /// <summary>若角色没有完整落在所在屏幕的工作区内，就收回去。
        /// 工作区每次都向系统现查（不经过会过期的缓存）：任务栏显隐、分辩率变化、锁屏再解锁之后，
        /// 拿到的也是此刻的真实值。多块屏幕时取与窗口重叠最多（都不重叠时离得最近）的那块。</summary>
        private void EnsureInsideNearestWorkArea()
        {
            Rect workArea;
            if (!TryGetNearestWorkArea(out workArea))
                return;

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
            // 探头时选了「回到默认位置」：探头到此为止（不回原位），直接去右下角
            if (_peekActive)
                DriveFrame(() => { _animator.AbandonPeek(PetClock.NowMs, "reset"); return true; });

            Rect workArea = SystemParameters.WorkArea;
            const double RightGap = 24.0;
            double left = workArea.Right - Width + _contentMargin.Right - RightGap;
            double top = workArea.Bottom - Height + _contentMargin.Bottom;
            ClampCharacterInto(workArea, ref left, ref top);
            Left = left;
            Top = top;
        }

        // ---------------- 侧边探头：窗口贴到屏幕右边缘，播完回来 ----------------
        //
        // 探头素材里角色贴在画布最右边、被画布边缘切掉一半，所以必须让画布右边缘就是屏幕右边缘，
        // 看起来才像从屏幕外面探进来。开始时记住位置并把窗口挪过去，结束时挪回来。

        /// <summary>探头素材里角色最低的一点离窗口顶部多远（DIP），用来保证探头时脚不被任务栏挡住。</summary>
        private void EnsurePeekFeetKnown()
        {
            if (_peekFeetReady)
                return;
            ActionClip peek;
            if (!_clips.TryGetValue(PetActions.Peek.Key, out peek))
                return;

            Int32Rect bounds = PetAssetLoader.GetContentBounds(peek.Frames);
            PetFrame frame = peek.Frames[0];
            if (bounds.Width <= 0 || bounds.Height <= 0 || frame.MaskHeight <= 0)
                return;
            _peekFeetBottom = (bounds.Y + bounds.Height) * Height / frame.MaskHeight;
            _peekFeetReady = true;
        }

        /// <summary>探头开始：记住现在的位置，把画布右边缘贴到这块屏幕的右边缘（任务栏竖在右边时贴到任务栏左边）。</summary>
        private void OnPeekStarted()
        {
            if (_peekActive)
                return;         // 已经在探头（菜单里又选了一次）：位置记录和窗口都不动，只是从头重播

            // 极少见：用户正按着角色时探头开始。窗口马上要挪走，这次按压作废
            if (_tracker.IsPressed)
                DropPress();

            _peekActive = true;
            _peekSavedLeft = Left;
            _peekSavedTop = Top;
            EnsurePeekFeetKnown();

            Rect workArea;
            if (!TryGetNearestWorkArea(out workArea))
                return;

            double left = workArea.Right - Width;
            double top = Top;
            if (_peekFeetReady)
            {
                // 探头画面里角色比站立时低。脚会伸到任务栏下面时，临时抬高一点
                double lowest = workArea.Bottom - _peekFeetBottom;
                if (top > lowest)
                    top = lowest;
            }
            PetTrace.Log("peek\tbegin\t" + Left + "\t" + Top + "\t-> " + left + "\t" + top);
            Left = left;
            Top = top;
        }

        /// <summary>探头结束：回到探头前的位置。被拖走、被送去默认位置时不回。</summary>
        private void OnPeekFinished(string reason)
        {
            if (!_peekActive)
                return;
            _peekActive = false;
            PetTrace.Log("peek\t" + reason + "\t" + Left + "\t" + Top);

            if (reason == "dragged" || reason == "reset")
                return;

            Left = _peekSavedLeft;
            Top = _peekSavedTop;
            // 探头期间屏幕大小或任务栏位置可能变了：回去以后再确认一次在屏幕里
            EnsureInsideNearestWorkArea();
            PetTrace.Log("peek\trestored\t" + Left + "\t" + Top);

            // 用户按住角色不放时探头播完了：窗口已经挪回去，这次按压作废，免得松手时误判成点击或拖动
            if (_tracker.IsPressed)
                DropPress();
        }

        /// <summary>作废当前这次按压：不触发点击，也不算拖动。</summary>
        private void DropPress()
        {
            _tracker.Cancel();
            EndPointerVisuals();
            ReleaseCapture();
            _animator.NoteInteractionEnded(PetClock.NowMs);
        }

        // ---------------- 右键菜单与托盘 ----------------

        private ContextMenu BuildContextMenu()
        {
            var menu = new ContextMenu();
            menu.Opened += (s, e) => { _openMenus++; };
            menu.Closed += (s, e) => { MenuClosed(); };

            foreach (ActionDef def in PetActions.All)
            {
                if (def.DisplayName == null)
                    continue;

                ActionDef action = def;
                var item = new MenuItem { Header = def.DisplayName };
                item.Click += (s, e) => PlayMenuAction(action);
                menu.Items.Add(item);
                _actionMenuItems[def.Key] = item;
            }

            menu.Items.Add(new Separator());

            // 「大小」子菜单：五档，当前档打勾。点已打勾的那一项不会取消勾选（处理函数会把勾补回去）
            var sizeMenu = new MenuItem { Header = "大小" };
            foreach (int option in PetSettings.SizePercentOptions)
            {
                int percent = option;
                var sizeItem = new MenuItem { Header = percent + "%", IsCheckable = true, Tag = percent };
                sizeItem.Click += (s, e) => SetSizePercent(percent);
                sizeMenu.Items.Add(sizeItem);
                _sizeMenuItems.Add(sizeItem);
            }
            menu.Items.Add(sizeMenu);

            var resetItem = new MenuItem { Header = "回到默认位置（右下角）" };
            resetItem.Click += (s, e) => ResetToDefaultPosition();
            var exitItem = new MenuItem { Header = "退出桌宠" };
            exitItem.Click += (s, e) => Close();

            menu.Items.Add(resetItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(exitItem);
            UpdateSizeMenuChecks();
            return menu;
        }

        // ---------------- 大小 ----------------

        /// <summary>
        /// 换到另一档大小（percent 须是 PetSettings.SizePercentOptions 里的一项）。
        /// 宽和高乘同一个系数；角色站立时的脚底中心留在原地，放不下就收进屏幕；然后记住这次的选择。
        /// </summary>
        private void SetSizePercent(int percent)
        {
            if (!PetSizing.IsSizeOption(percent))
                return;

            if (percent != _sizePercent)
            {
                // 正在探头时窗口贴在屏幕右边：先让它回原位，再在原位换大小
                if (_peekActive)
                    DriveFrame(() => { _animator.AbandonPeek(PetClock.NowMs, "replaced"); return true; });
                // 用户正按着角色：窗口马上要变大小，这次按压作废
                if (_tracker.IsPressed)
                    DropPress();

                // 旧尺寸下的脚底中心（屏幕坐标）。窗口位置只能落在整像素上：连续换档时如果每一步都从取整后的位置重算，
                // 误差会一点点累积（来回换几次就偏 1 像素）。窗口没被挪动过，就沿用上次固定住的脚底中心，换来换去都在原位。
                Point oldFeet = PetSizing.FeetCentre(_contentMargin, new Size(Width, Height));
                Point feetScreen;
                if (_sizeFeetKnown && Left == _sizeAnchorLeft && Top == _sizeAnchorTop)
                {
                    feetScreen = _sizeFeetScreen;
                }
                else
                {
                    feetScreen = new Point(Left + oldFeet.X, Top + oldFeet.Y);
                }

                _sizePercent = percent;
                Size newSize = PetSizing.WindowSizeFor(percent);
                Width = newSize.Width;
                Height = newSize.Height;
                UpdateLayout();             // 让点击判定马上用上新尺寸，不等下一次布局
                ComputeContentMargin();     // 留白是按窗口尺寸算的，必须重算
                _peekFeetReady = false;     // 探头时“脚底离窗口顶部多远”同理，下次用到时重算

                // 收进现在这块屏幕的工作区（和拖动松手后用的是同一个规则）
                Rect bounds = SystemParameters.WorkArea;
                Rect workArea;
                if (TryGetNearestWorkArea(out workArea))
                    bounds = workArea;
                Point position = PetSizing.PositionKeepingFeet(feetScreen, _contentMargin, newSize, bounds);
                Left = position.X;
                Top = position.Y;

                // 记下这次实际固定住的脚底中心（贴边时可能被推过）和窗口落点，下一次换档沿用
                Point newFeet = PetSizing.FeetCentre(_contentMargin, newSize);
                _sizeFeetScreen = new Point(position.X + newFeet.X, position.Y + newFeet.Y);
                _sizeFeetKnown = true;
                _sizeAnchorLeft = Left;
                _sizeAnchorTop = Top;
            }

            UpdateSizeMenuChecks();
            PetUserSettings.SaveSizePercent(percent);
            PetTrace.Log("size\t" + percent + "\t" + (int)Width + "x" + (int)Height + "\t" + Left + "\t" + Top);
        }

        /// <summary>「大小」子菜单（右键菜单和托盘菜单）里，只有当前档打勾。</summary>
        private void UpdateSizeMenuChecks()
        {
            foreach (MenuItem item in _sizeMenuItems)
            {
                bool current = (int)item.Tag == _sizePercent;
                if (item.IsChecked != current)
                    item.IsChecked = current;
            }
            foreach (WinForms.ToolStripMenuItem item in _traySizeItems)
                item.Checked = (int)item.Tag == _sizePercent;
        }

        private void PlayMenuAction(ActionDef def)
        {
            bool played = DriveFrame(() => _animator.PlayAction(def.Key, PetClock.NowMs));
            PetTrace.Log(played ? "action\t" + def.Key : "action-unavailable\t" + def.Key);
        }

        /// <summary>菜单关掉了：自动动作从这一刻重新计时，不会菜单一关角色就自己动起来。</summary>
        private void MenuClosed()
        {
            if (_openMenus > 0)
                _openMenus--;
            _animator.NoteInteractionEnded(PetClock.NowMs);
        }

        /// <summary>动作还没加载完时，菜单里对应的项是灰的。</summary>
        private void UpdateMenuEnabledState()
        {
            foreach (ActionDef def in PetActions.All)
            {
                if (def.DisplayName == null)
                    continue;

                bool ready = _animator.IsActionReady(def.Key);
                MenuItem item;
                if (_actionMenuItems.TryGetValue(def.Key, out item) && item != null)
                    item.IsEnabled = ready;
                WinForms.ToolStripMenuItem trayItem;
                if (_trayActionItems.TryGetValue(def.Key, out trayItem) && trayItem != null)
                    trayItem.Enabled = ready;
            }
        }

        private void InitTrayIcon()
        {
            ActionClip idle = _clips[PetActions.Idle.Key];
            _trayIconHandle = PetAssetLoader.CreateTrayIconHandle(
                idle.Frames[0],
                PetAssetLoader.GetContentBounds(idle.Frames));

            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "桌面宠物（右键可退出）",
                Visible = true,
                Icon = _trayIconHandle != IntPtr.Zero
                    ? Drawing.Icon.FromHandle(_trayIconHandle)
                    : Drawing.SystemIcons.Application
            };

            var trayMenu = new WinForms.ContextMenuStrip();
            trayMenu.Opened += (s, e) => { _openMenus++; };
            trayMenu.Closed += (s, e) => { MenuClosed(); };
            foreach (ActionDef def in PetActions.All)
            {
                if (def.DisplayName == null)
                    continue;

                ActionDef action = def;
                var item = new WinForms.ToolStripMenuItem(def.DisplayName);
                item.Click += (s, e) => PlayMenuAction(action);
                trayMenu.Items.Add(item);
                _trayActionItems[def.Key] = item;
            }

            trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            var traySizeMenu = new WinForms.ToolStripMenuItem("大小");
            foreach (int option in PetSettings.SizePercentOptions)
            {
                int percent = option;
                var sizeItem = new WinForms.ToolStripMenuItem(percent + "%") { Tag = percent };
                sizeItem.Click += (s, e) => SetSizePercent(percent);
                traySizeMenu.DropDownItems.Add(sizeItem);
                _traySizeItems.Add(sizeItem);
            }
            trayMenu.Items.Add(traySizeMenu);

            var resetItem = new WinForms.ToolStripMenuItem("回到默认位置（右下角）");
            resetItem.Click += (s, e) => ResetToDefaultPosition();
            var exitItem = new WinForms.ToolStripMenuItem("退出桌宠");
            exitItem.Click += (s, e) => Close();

            trayMenu.Items.Add(resetItem);
            trayMenu.Items.Add(new WinForms.ToolStripSeparator());
            trayMenu.Items.Add(exitItem);
            _trayIcon.ContextMenuStrip = trayMenu;

            UpdateMenuEnabledState();
            UpdateSizeMenuChecks();
        }
    }

    public static class Program
    {
        private const string SingleInstanceMutexName = "Local\\DesktopPet_V1_SingleInstance_Mutex";

        /// <summary>“请关闭”的信号。桌面上有快捷方式时，双击 = 打开，开着的时候再双击 = 关闭：
        /// 后启动的那个进程发现已经有桌宠在运行，就发这个信号然后自己退出，由已经在运行的那个关闭窗口。</summary>
        private const string ToggleEventName = "Local\\DesktopPet_V1_Toggle_Event";

        /// <summary>刚启动这么久以内收到的“请关闭”不执行：手抖连点了几下时，刚打开的桌宠不会被马上关掉。</summary>
        private const long ToggleGraceMs = 2000;

        [STAThread]
        public static void Main()
        {
            // 逐像素透明的小窗口用软件渲染更稳：不依赖显卡驱动，远程桌面/老显卡上不会出现黑底，
            // 实测内存也比 GPU 渲染少约 90MB。
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            Stopwatch age = Stopwatch.StartNew();

            bool createdNew;
            using (var mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    AskRunningInstanceToExit();
                    return;
                }

                // 信号句柄从现在起一直拿到进程结束：后启动的进程随时找得到它，发来的信号不会丢。
                bool signalIsNew;
                var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ToggleEventName, out signalIsNew);
                if (!signalIsNew)
                {
                    // 信号已经存在：不带它原来的状态，刚启动的桌宠不该被上一个留下的信号关掉。
                    signal.Reset();
                }

                bool usePackage;
                string assetsRoot = PetAssets.FindAssetsRoot(AppDomain.CurrentDomain.BaseDirectory, out usePackage);
                if (assetsRoot == null)
                {
                    MessageBox.Show(
                        "未找到桌宠素材。\n\n"
                        + "请把素材包「" + PetAssets.PackageFileName + "」放在「桌宠程序」文件夹旁边；\n"
                        + "或者放一个「" + PetAssets.LooseFolderName + "」文件夹，里面包含这几组动作的子文件夹"
                        + "（后来加的动作包放在别的文件夹里也行，只要它里面也有一个「" + PetAssets.LooseFolderName + "」）："
                        + PetActions.All.Select(d => d.FolderName).Aggregate((a, b) => a + "、" + b)
                        + "。",
                        "找不到桌宠素材", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    var window = new PetWindow(assetsRoot, usePackage);
                    using (new ToggleListener(signal, window, age))
                    {
                        app.Run(window);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("启动桌宠失败：\n" + ex.Message, "桌面宠物错误",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        /// <summary>已经有桌宠在运行时由后启动的进程调用：发“请关闭”的信号，然后它自己就退出了。</summary>
        private static void AskRunningInstanceToExit()
        {
            try
            {
                EventWaitHandle signal;
                if (EventWaitHandle.TryOpenExisting(ToggleEventName, out signal))
                {
                    using (signal)
                    {
                        signal.Set();
                    }
                    return;
                }

                // 已经在运行的那个还没建好信号（它刚启动的那一瞬间）。建一个发过信号的：
                // 这里的句柄一关它就消失，不会留给以后启动的桌宠。
                using (signal = new EventWaitHandle(true, EventResetMode.AutoReset, ToggleEventName))
                {
                }
            }
            catch (Exception ex)
            {
                PetTrace.Log("toggle\tfailed: " + ex.GetType().Name);
            }
        }

        /// <summary>监听“请关闭”的信号，收到以后在界面线程上关闭窗口（和右键菜单的「退出桌宠」走同一条路）。
        /// 信号句柄归 Main 所有，这里只负责监听。</summary>
        private sealed class ToggleListener : IDisposable
        {
            private readonly RegisteredWaitHandle _registration;
            private readonly Window _window;
            private readonly Stopwatch _age;

            public ToggleListener(EventWaitHandle signal, Window window, Stopwatch age)
            {
                _window = window;
                _age = age;
                _registration = ThreadPool.RegisterWaitForSingleObject(
                    signal, delegate { OnSignalled(); }, null, Timeout.Infinite, false);
            }

            private void OnSignalled()
            {
                _window.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (_age.ElapsedMilliseconds < ToggleGraceMs)
                    {
                        PetTrace.Log("toggle\tignored: just started");
                        return;
                    }
                    PetTrace.Log("toggle\tclose");
                    _window.Close();
                }));
            }

            public void Dispose()
            {
                _registration.Unregister(null);
            }
        }
    }
}
