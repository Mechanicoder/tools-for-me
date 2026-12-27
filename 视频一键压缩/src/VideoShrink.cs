using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VideoShrink
{
    // 视频探测结果
    internal sealed class ProbeResult
    {
        public string VideoCodec = "";
        public string AudioCodec = "";
        public int Width;
        public int Height;
        public double Fps;
        public double Duration;
        public long VideoBitRate;
        public long FileSize;
        public string PixFmt = "";
        public string ColorTransfer = "";
        public int AudioChannels;
        public int Rotation;
    }

    // 单个文件的处理方案
    internal sealed class JobPlan
    {
        public string Input = "";
        public string Output = "";
        public string VideoFilter = "";
        public string VideoArgs = "";      // 正式编码用（含 mp4 专用参数）
        public string SampleVideoArgs = ""; // 试编码用（容器为 mkv，去掉 tag）
        public string AudioArgs = "";
        public int AudioKbps;
        public string Desc = "";
        public long EstimatedBytes;
        public bool Skip;
        public string SkipReason = "";
    }

    internal static class Ff
    {
        public static string Ffmpeg = "ffmpeg.exe";
        public static string Ffprobe = "ffprobe.exe";
        public static bool Found;

        public static void Resolve()
        {
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            string[] dirs = new string[]
            {
                dir,
                Path.Combine(dir, "bin"),
                Path.Combine(dir, "ffmpeg")
            };
            for (int i = 0; i < dirs.Length; i++)
            {
                string f = Path.Combine(dirs[i], "ffmpeg.exe");
                string p = Path.Combine(dirs[i], "ffprobe.exe");
                if (File.Exists(f) && File.Exists(p))
                {
                    Ffmpeg = f;
                    Ffprobe = p;
                    Found = true;
                    return;
                }
            }
            // 回退到 PATH
            try
            {
                string dummy;
                RunCapture("ffmpeg.exe", "-version", out dummy);
                Ffmpeg = "ffmpeg.exe";
                Ffprobe = "ffprobe.exe";
                Found = true;
            }
            catch
            {
                Found = false;
            }
        }

        private static string Q(string s)
        {
            return "\"" + s + "\"";
        }

        private static string Inv(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static string RunCapture(string exe, string args, out string stderr)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                string err = "";
                p.Start();
                Thread t = new Thread(delegate ()
                {
                    try { err = p.StandardError.ReadToEnd(); }
                    catch { }
                });
                t.IsBackground = true;
                t.Start();
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                t.Join(3000);
                stderr = err;
                return output;
            }
        }

        private static Dictionary<string, string> ParseFlat(string text)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                int idx = lines[i].IndexOf('=');
                if (idx <= 0) continue;
                string k = lines[i].Substring(0, idx).Trim();
                string v = lines[i].Substring(idx + 1).Trim();
                if (v == "N/A") continue;
                d[k] = v;
            }
            return d;
        }

        private static double ParseDouble(Dictionary<string, string> d, string key)
        {
            string v;
            if (!d.TryGetValue(key, out v)) return 0;
            double r;
            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            return 0;
        }

        private static double ParseRate(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                double a, b;
                if (double.TryParse(s.Substring(0, slash), NumberStyles.Any, CultureInfo.InvariantCulture, out a) &&
                    double.TryParse(s.Substring(slash + 1), NumberStyles.Any, CultureInfo.InvariantCulture, out b) && b > 0)
                    return a / b;
                return 0;
            }
            double r;
            double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out r);
            return r;
        }

        public static ProbeResult Probe(string file)
        {
            ProbeResult r = new ProbeResult();
            r.FileSize = new FileInfo(file).Length;

            string err;
            string o = RunCapture(Ffprobe,
                "-v error -select_streams v:0 -show_entries stream=codec_name,width,height,avg_frame_rate,r_frame_rate,bit_rate,pix_fmt,color_transfer,duration:stream_tags=rotate:stream_side_data=rotation -of default=noprint_wrappers=1 " + Q(file),
                out err);
            Dictionary<string, string> d = ParseFlat(o);
            if (!d.ContainsKey("codec_name") && d.Count == 0)
                throw new Exception("无法解析视频信息：" + err.Trim());

            d.TryGetValue("codec_name", out r.VideoCodec);
            if (r.VideoCodec == null) r.VideoCodec = "";
            r.Width = (int)ParseDouble(d, "width");
            r.Height = (int)ParseDouble(d, "height");
            r.Fps = ParseRate(d.ContainsKey("avg_frame_rate") ? d["avg_frame_rate"] : "");
            if (r.Fps <= 0) r.Fps = ParseRate(d.ContainsKey("r_frame_rate") ? d["r_frame_rate"] : "");
            r.VideoBitRate = (long)ParseDouble(d, "bit_rate");
            r.Duration = ParseDouble(d, "duration");
            d.TryGetValue("pix_fmt", out r.PixFmt);
            if (r.PixFmt == null) r.PixFmt = "";
            d.TryGetValue("color_transfer", out r.ColorTransfer);
            if (r.ColorTransfer == null) r.ColorTransfer = "";
            r.Rotation = (int)ParseDouble(d, "rotation");
            if (r.Rotation == 0) r.Rotation = (int)ParseDouble(d, "rotate");

            // 容器信息
            string o2 = RunCapture(Ffprobe,
                "-v error -show_entries format=duration,bit_rate,size -of default=noprint_wrappers=1 " + Q(file),
                out err);
            Dictionary<string, string> f = ParseFlat(o2);
            if (r.Duration <= 0) r.Duration = ParseDouble(f, "duration");
            if (r.Duration <= 0 && r.Fps > 0) r.Duration = 0;
            long fmtBitRate = (long)ParseDouble(f, "bit_rate");
            if (r.VideoBitRate <= 0) r.VideoBitRate = (long)(fmtBitRate * 0.93);
            if (r.VideoBitRate <= 0 && r.Duration > 0)
                r.VideoBitRate = (long)(r.FileSize * 8.0 / r.Duration * 0.93);

            // 音频
            string o3 = RunCapture(Ffprobe,
                "-v error -select_streams a:0 -show_entries stream=codec_name,channels -of default=noprint_wrappers=1 " + Q(file),
                out err);
            Dictionary<string, string> a = ParseFlat(o3);
            if (a.ContainsKey("codec_name"))
            {
                a.TryGetValue("codec_name", out r.AudioCodec);
                r.AudioChannels = (int)ParseDouble(a, "channels");
            }
            if (r.AudioCodec == null) r.AudioCodec = "";

            if (r.Width <= 0 || r.Height <= 0)
                throw new Exception("未找到视频流");
            return r;
        }

        // 判断是否旋转 90/270 度，返回显示方向的有效宽高
        private static void EffectiveSize(ProbeResult p, out int w, out int h)
        {
            w = p.Width;
            h = p.Height;
            int rot = Math.Abs(p.Rotation) % 360;
            if (rot == 90 || rot == 270)
            {
                w = p.Height;
                h = p.Width;
            }
        }

        public static JobPlan MakePlan(string file, ProbeResult p, bool minMode)
        {
            JobPlan plan = new JobPlan();
            plan.Input = file;

            int effW, effH;
            EffectiveSize(p, out effW, out effH);
            int longSide = Math.Max(effW, effH);
            int shortSide = Math.Min(effW, effH);

            double bpp = 0;
            if (p.Width > 0 && p.Height > 0 && p.Fps > 0 && p.VideoBitRate > 0)
                bpp = (double)p.VideoBitRate / ((double)p.Width * p.Height * p.Fps);

            // HDR：兼容模式做色调映射转 SDR，极限模式保留 HDR（10bit HEVC）
            bool hdr = p.ColorTransfer == "smpte2084" || p.ColorTransfer == "arib-std-b67";

            bool modern = p.VideoCodec == "hevc" || p.VideoCodec == "av1" || p.VideoCodec == "vp9";
            double modernLimit = minMode ? 0.05 : 0.10;
            if (modern && bpp > 0 && bpp < modernLimit)
            {
                plan.Skip = true;
                plan.SkipReason = "源已是 " + p.VideoCodec.ToUpperInvariant() + " 且码率很低，重新编码不会更小";
                return plan;
            }
            if (!modern && bpp > 0 && bpp < 0.045)
            {
                plan.Skip = true;
                plan.SkipReason = "源已高度压缩，继续压缩只会损失画质";
                return plan;
            }

            // 缩放：长边不超过 1920，短边不超过 1080
            double s = 1.0;
            if (longSide > 1920) s = Math.Min(s, 1920.0 / longSide);
            if (shortSide > 1080) s = Math.Min(s, 1080.0 / shortSide);

            List<string> filters = new List<string>();
            if (p.Fps > 60.5)
                filters.Add("fps=60");
            if (s < 0.999)
            {
                int ow = (int)(Math.Round(effW * s / 2.0) * 2);
                int oh = (int)(Math.Round(effH * s / 2.0) * 2);
                if (ow < 2) ow = 2;
                if (oh < 2) oh = 2;
                filters.Add("scale=" + ow + ":" + oh + ":flags=lanczos");
            }
            if (hdr)
            {
                if (minMode)
                {
                    filters.Add("format=yuv420p10le");
                }
                else
                {
                    // 线性化 → BT.709 色域 → Hable 色调映射 → 回到 BT.709 8bit
                    filters.Add("zscale=t=linear:npl=100");
                    filters.Add("format=gbrpf32le");
                    filters.Add("zscale=p=bt709");
                    filters.Add("tonemap=tonemap=hable:desat=0");
                    filters.Add("zscale=t=bt709:m=bt709:r=tv");
                    filters.Add("format=yuv420p");
                }
            }
            if (filters.Count > 0)
                plan.VideoFilter = string.Join(",", filters.ToArray());

            string vf = plan.VideoFilter.Length > 0 ? "-vf \"" + plan.VideoFilter + "\" " : "";
            string pixFmt = (hdr && minMode) ? "yuv420p10le" : "yuv420p";
            string colorArgs = "";
            if (hdr)
            {
                if (minMode)
                    colorArgs = " -color_primaries bt2020 -color_trc " + p.ColorTransfer + " -colorspace bt2020nc";
                else
                    colorArgs = " -color_primaries bt709 -color_trc bt709 -colorspace bt709";
            }

            if (minMode)
            {
                int crf = hdr ? 28 : 26;
                string x265 = "log-level=error";
                if (hdr)
                    x265 += ":hdr-opt=1:repeat-headers=1:colorprim=bt2020:transfer=" + p.ColorTransfer + ":colormatrix=bt2020nc";
                plan.SampleVideoArgs = "-map 0:v:0 " + vf + "-c:v libx265 -preset slow -crf " + crf + " -pix_fmt " + pixFmt + " -x265-params " + x265 + colorArgs;
                plan.VideoArgs = plan.SampleVideoArgs + " -tag:v hvc1";
                plan.Desc = "HEVC CRF" + crf + (hdr ? " · HDR保留" : "");
            }
            else
            {
                plan.SampleVideoArgs = "-map 0:v:0 " + vf + "-c:v libx264 -preset slow -crf 23 -profile:v high -pix_fmt yuv420p" + colorArgs;
                plan.VideoArgs = plan.SampleVideoArgs;
                plan.Desc = hdr ? "H.264 CRF23 · HDR→SDR" : "H.264 CRF23";
            }

            if (p.AudioCodec.Length == 0)
            {
                plan.AudioArgs = "-an";
                plan.AudioKbps = 0;
            }
            else
            {
                int kbps = minMode ? (p.AudioChannels > 2 ? 160 : 96) : (p.AudioChannels > 2 ? 192 : 128);
                plan.AudioKbps = kbps;
                plan.AudioArgs = "-map 0:a? -c:a aac -b:a " + kbps + "k";
            }

            string suffix = minMode ? "_min" : "_h264";
            string dir = Path.GetDirectoryName(file);
            string baseName = Path.GetFileNameWithoutExtension(file);
            string outPath = Path.Combine(dir, baseName + suffix + ".mp4");
            int n = 2;
            while (File.Exists(outPath))
            {
                outPath = Path.Combine(dir, baseName + suffix + " (" + n + ").mp4");
                n++;
            }
            plan.Output = outPath;

            string sizeDesc = p.Width + "x" + p.Height;
            if (s < 0.999)
            {
                int ow = (int)(Math.Round(effW * s / 2.0) * 2);
                int oh = (int)(Math.Round(effH * s / 2.0) * 2);
                sizeDesc += "→" + ow + "x" + oh;
            }
            plan.Desc += " · " + sizeDesc;
            if (p.Fps > 60.5) plan.Desc += " · 60fps";
            if (plan.AudioKbps > 0) plan.Desc += " · 音频" + plan.AudioKbps + "k";
            return plan;
        }

        // 抽取 3 段样本试编码，估算最终体积
        public static long EstimateBytes(JobPlan plan, ProbeResult p)
        {
            if (p.Duration < 15) return 0;
            double[] ratios = new double[] { 0.15, 0.5, 0.85 };
            double sampleSec = 8;
            long bytes = 0;
            double sec = 0;
            string tmp = Path.Combine(Path.GetTempPath(), "vs_sample_" + Guid.NewGuid().ToString("N") + ".mkv");
            try
            {
                for (int i = 0; i < ratios.Length; i++)
                {
                    double t = p.Duration * ratios[i] - sampleSec / 2.0;
                    if (t < 0) t = 0;
                    if (t + sampleSec > p.Duration) t = p.Duration - sampleSec;
                    string args = "-hide_banner -nostdin -v error -y -ss " + Inv(t) + " -t " + Inv(sampleSec) +
                                  " -i " + Q(plan.Input) + " " +
                                  plan.SampleVideoArgs + " -an -f matroska " + Q(tmp);
                    string err;
                    RunCapture(Ffmpeg, args, out err);
                    if (!File.Exists(tmp)) continue;
                    long len = new FileInfo(tmp).Length;
                    if (len <= 0) continue;
                    bytes += len;
                    sec += sampleSec;
                    try { File.Delete(tmp); } catch { }
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            if (sec <= 0) return 0;
            double vbps = bytes / sec;
            long total = (long)(vbps * p.Duration);
            total += (long)(plan.AudioKbps * 1000.0 / 8.0 * p.Duration);
            total += (long)(total * 0.01);
            return total;
        }

        public static bool Encode(JobPlan plan, double duration, Action<double, string> report, Func<bool> isCancelled, out string error, out double elapsedSec)
        {
            error = "";
            elapsedSec = 0;
            string args = "-hide_banner -nostdin -y -i " + Q(plan.Input) + " " +
                          plan.VideoArgs + " " + plan.AudioArgs +
                          " -map_metadata 0 -metadata:s:v rotate=0 -sn -movflags +faststart " + Q(plan.Output);

            ProcessStartInfo psi = new ProcessStartInfo(Ffmpeg, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            StringBuilder errBuf = new StringBuilder();
            Stopwatch sw = Stopwatch.StartNew();
            bool cancelled = false;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.ErrorDataReceived += delegate (object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (errBuf)
                    {
                        if (errBuf.Length < 8000) errBuf.AppendLine(e.Data);
                    }
                };
                p.Start();
                p.BeginErrorReadLine();

                double lastPct = -1;
                DateTime lastReport = DateTime.MinValue;
                string speedText = "";
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (isCancelled())
                    {
                        cancelled = true;
                        try { p.Kill(); } catch { }
                        break;
                    }
                    line = line.Trim();
                    if (line.StartsWith("out_time_us=") || line.StartsWith("out_time_ms="))
                    {
                        string v = line.Substring(line.IndexOf('=') + 1);
                        double us;
                        if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out us) && duration > 0)
                        {
                            double s = Math.Max(0, us / 1000000.0);
                            double pct = Math.Min(99.9, s / duration * 100.0);
                            if (DateTime.Now - lastReport > TimeSpan.FromMilliseconds(200) || pct - lastPct > 1)
                            {
                                lastReport = DateTime.Now;
                                lastPct = pct;
                                report(pct, BuildStatus(s, speedText, duration));
                            }
                        }
                    }
                    else if (line.StartsWith("speed="))
                    {
                        string v = line.Substring(6).Trim();
                        if (v != "N/A") speedText = v;
                    }
                }

                p.WaitForExit();
                elapsedSec = sw.Elapsed.TotalSeconds;

                if (cancelled || isCancelled())
                {
                    error = "已取消";
                    TryDelete(plan.Output);
                    return false;
                }
                if (p.ExitCode != 0)
                {
                    error = LastLines(errBuf.ToString(), 4);
                    if (error.Length == 0) error = "ffmpeg 退出码 " + p.ExitCode;
                    TryDelete(plan.Output);
                    return false;
                }
                report(100, "完成");
            }

            if (!File.Exists(plan.Output) || new FileInfo(plan.Output).Length <= 0)
            {
                error = "未生成输出文件";
                return false;
            }
            return true;
        }

        private static string BuildStatus(double done, string speed, double duration)
        {
            string text = "已处理 " + TimeSpan.FromSeconds(done).ToString(@"mm\:ss") + " / " +
                          TimeSpan.FromSeconds(duration).ToString(@"hh\:mm\:ss");
            if (!string.IsNullOrEmpty(speed))
            {
                text += "  ·  速度 " + speed;
                double sp;
                string num = speed.TrimEnd('x', 'X');
                if (double.TryParse(num, NumberStyles.Any, CultureInfo.InvariantCulture, out sp) && sp > 0.01)
                {
                    double remain = Math.Max(0, duration - done) / sp;
                    text += "  ·  剩余 " + FormatRemain(remain);
                }
            }
            return text;
        }

        private static string FormatRemain(double sec)
        {
            if (sec < 60) return Math.Ceiling(sec).ToString("0") + "秒";
            if (sec < 3600) return Math.Ceiling(sec / 60).ToString("0") + "分钟";
            return (sec / 3600.0).ToString("0.0") + "小时";
        }

        private static string LastLines(string text, int count)
        {
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int start = Math.Max(0, lines.Length - count);
            StringBuilder sb = new StringBuilder();
            for (int i = start; i < lines.Length; i++)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(lines[i].Trim());
            }
            return sb.ToString();
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly List<string> _files;
        private bool _minMode;
        private readonly bool _autoExit;

        private Panel _startPanel;
        private Panel _runPanel;
        private Label _lblFile;
        private Label _lblStatus;
        private ProgressBar _bar;
        private TextBox _txtLog;
        private Button _btnCancel;
        private Button _btnOpen;

        private Thread _worker;
        private volatile bool _cancel;
        private bool _finished;
        private string _lastOutputDir;
        private int _okCount;
        private int _skipCount;
        private long _savedBytes;

        public MainForm(List<string> files, bool minMode, bool autoExit)
        {
            _files = files;
            _minMode = minMode;
            _autoExit = autoExit;

            Text = "视频压缩" + (minMode ? " · 极限模式" : " · 兼容模式");
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(680, 444);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;

            Label title = new Label();
            title.Text = "视频压缩";
            title.Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
            title.Location = new Point(22, 14);
            title.AutoSize = true;
            Controls.Add(title);

            BuildStartPanel();
            BuildRunPanel();

            bool hasFiles = files != null && files.Count > 0;
            _startPanel.Visible = !hasFiles;
            _runPanel.Visible = hasFiles;

            if (hasFiles)
            {
                Shown += delegate { StartWork(); };
            }
            FormClosing += OnClosing;
        }

        private void BuildStartPanel()
        {
            _startPanel = new Panel();
            _startPanel.Location = new Point(0, 56);
            _startPanel.Size = new Size(680, 380);
            Controls.Add(_startPanel);

            Label hint = new Label();
            hint.Text = "自动探测视频参数并选择合适参数，结果保存到源文件所在目录，原文件不会被修改。";
            hint.Location = new Point(24, 2);
            hint.Size = new Size(632, 44);
            hint.ForeColor = Color.FromArgb(90, 90, 90);
            _startPanel.Controls.Add(hint);

            Button b1 = new Button();
            b1.Text = "一键压缩（兼容 H.264）\n任何设备均可播放，通常减少 40%~60% 体积";
            b1.TextAlign = ContentAlignment.MiddleCenter;
            b1.Location = new Point(24, 52);
            b1.Size = new Size(632, 66);
            b1.Click += delegate { ChooseFiles(false); };
            _startPanel.Controls.Add(b1);

            Button b2 = new Button();
            b2.Text = "一键极限压缩（体积最小）\nHEVC 编码，同画质再省一半，通常减少 60%~85% 体积";
            b2.TextAlign = ContentAlignment.MiddleCenter;
            b2.Location = new Point(24, 130);
            b2.Size = new Size(632, 66);
            b2.Click += delegate { ChooseFiles(true); };
            _startPanel.Controls.Add(b2);

            Label note = new Label();
            note.Text = "也可以把视频直接拖到本程序图标上。\n右键菜单入口：Windows 11 需在“显示更多选项”中展开。\nHDR 视频：兼容模式转为 SDR，极限模式保留 HDR。";
            note.Location = new Point(24, 208);
            note.Size = new Size(632, 84);
            note.ForeColor = Color.FromArgb(110, 110, 110);
            _startPanel.Controls.Add(note);
        }

        private void BuildRunPanel()
        {
            _runPanel = new Panel();
            _runPanel.Location = new Point(0, 56);
            _runPanel.Size = new Size(680, 380);
            Controls.Add(_runPanel);

            _lblFile = new Label();
            _lblFile.Location = new Point(24, 4);
            _lblFile.Size = new Size(632, 22);
            _lblFile.AutoEllipsis = true;
            _runPanel.Controls.Add(_lblFile);

            _bar = new ProgressBar();
            _bar.Location = new Point(24, 30);
            _bar.Size = new Size(632, 20);
            _bar.Minimum = 0;
            _bar.Maximum = 100;
            _runPanel.Controls.Add(_bar);

            _lblStatus = new Label();
            _lblStatus.Location = new Point(24, 56);
            _lblStatus.Size = new Size(632, 20);
            _lblStatus.ForeColor = Color.FromArgb(90, 90, 90);
            _runPanel.Controls.Add(_lblStatus);

            _txtLog = new TextBox();
            _txtLog.Location = new Point(24, 82);
            _txtLog.Size = new Size(632, 248);
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.FromArgb(248, 248, 248);
            _txtLog.Font = new Font("Consolas", 9F);
            _runPanel.Controls.Add(_txtLog);

            _btnOpen = new Button();
            _btnOpen.Text = "打开输出目录";
            _btnOpen.Location = new Point(372, 340);
            _btnOpen.Size = new Size(140, 30);
            _btnOpen.Visible = false;
            _btnOpen.Click += delegate
            {
                if (!string.IsNullOrEmpty(_lastOutputDir))
                {
                    try { Process.Start("explorer.exe", "\"" + _lastOutputDir + "\""); } catch { }
                }
            };
            _runPanel.Controls.Add(_btnOpen);

            _btnCancel = new Button();
            _btnCancel.Text = "取消";
            _btnCancel.Location = new Point(524, 340);
            _btnCancel.Size = new Size(130, 30);
            _btnCancel.Click += delegate
            {
                if (_finished)
                {
                    Close();
                    return;
                }
                _cancel = true;
                _btnCancel.Enabled = false;
                _lblStatus.Text = "正在取消…";
            };
            _runPanel.Controls.Add(_btnCancel);
        }

        private void ChooseFiles(bool minMode)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Multiselect = true;
                dlg.Title = minMode ? "选择要极限压缩的视频" : "选择要压缩的视频";
                dlg.Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.m4v;*.ts;*.webm;*.mpg;*.mpeg;*.3gp|所有文件|*.*";
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _startPanel.Visible = false;
                _runPanel.Visible = true;
                _files.Clear();
                _files.AddRange(dlg.FileNames);
                _minMode = minMode;
                Text = "视频压缩" + (minMode ? " · 极限模式" : " · 兼容模式");
                StartWork();
            }
        }

        private void StartWork()
        {
            if (_worker != null && _worker.IsAlive) return;
            _worker = new Thread(Work);
            _worker.IsBackground = true;
            _worker.Start();
        }

        private void Work()
        {
            bool minMode = _minMode;

            try
            {
                if (!Ff.Found)
                {
                    Ui(delegate
                    {
                        AppendLine("[错误] 未找到 ffmpeg.exe / ffprobe.exe。");
                        AppendLine("请将它们与本程序放在同一目录（或 bin 子目录）后重试。");
                        _bar.Style = ProgressBarStyle.Blocks;
                        _bar.Value = 0;
                        _lblStatus.Text = "缺少转码组件";
                        _btnCancel.Text = "关闭";
                        _finished = true;
                    });
                    return;
                }

                List<string> files = new List<string>(_files);
                for (int i = 0; i < files.Count; i++)
                {
                    if (_cancel) break;
                    ProcessOne(files[i], minMode, i + 1, files.Count);
                }
                Finish();
            }
            catch (Exception ex)
            {
                Ui(delegate
                {
                    AppendLine("[错误] " + ex.Message);
                    _lblStatus.Text = "处理中断";
                });
            }
        }

        private void ProcessOne(string file, bool minMode, int index, int total)
        {
            string name = Path.GetFileName(file);
            Ui(delegate
            {
                _lblFile.Text = "(" + index + "/" + total + ") " + name;
                _lblStatus.Text = "分析中…";
                _bar.Style = ProgressBarStyle.Marquee;
                _txtLog.AppendText("");
            });

            if (!File.Exists(file))
            {
                AddSkip(name, "文件不存在");
                return;
            }

            ProbeResult p;
            try
            {
                p = Ff.Probe(file);
            }
            catch (Exception ex)
            {
                AddSkip(name, "无法读取：" + ex.Message);
                return;
            }

            JobPlan plan = Ff.MakePlan(file, p, minMode);
            if (plan.Skip)
            {
                AddSkip(name, plan.SkipReason);
                return;
            }

            Ui(delegate { _lblStatus.Text = "抽样预演，估算最终体积…"; });
            long est = Ff.EstimateBytes(plan, p);
            plan.EstimatedBytes = est;
            if (est > 0 && est > p.FileSize * 0.93)
            {
                AddSkip(name, "预计只能省到 " + SizeText(est) + "，收益不足");
                return;
            }

            Ui(delegate
            {
                _bar.Style = ProgressBarStyle.Blocks;
                _bar.Value = 0;
                _lblStatus.Text = "准备编码…" + (est > 0 ? "  预计输出 " + SizeText(est) : "");
                _txtLog.AppendText("→ " + name + "  " + SizeText(p.FileSize) + "  " + plan.Desc +
                                   (est > 0 ? "  预计 " + SizeText(est) : "") + Environment.NewLine);
                _lastOutputDir = Path.GetDirectoryName(plan.Output);
            });

            string error;
            double elapsed;
            bool ok = Ff.Encode(plan,
                p.Duration,
                delegate (double pct, string status)
                {
                    Ui(delegate
                    {
                        if (_bar.Style == ProgressBarStyle.Blocks)
                        {
                            int v = (int)Math.Max(0, Math.Min(100, pct));
                            if (v != _bar.Value) _bar.Value = v;
                        }
                        _lblStatus.Text = status;
                    });
                },
                delegate { return _cancel; },
                out error, out elapsed);

            if (!ok)
            {
                if (_cancel) return;
                AddSkip(name, "编码失败：" + error);
                return;
            }

            long outSize = new FileInfo(plan.Output).Length;
            if (outSize >= p.FileSize * 0.97)
            {
                try { File.Delete(plan.Output); } catch { }
                AddSkip(name, "压缩后体积没有变小，已放弃输出");
                return;
            }

            long saved = p.FileSize - outSize;
            double ratio = saved * 100.0 / p.FileSize;
            string line = "[完成] " + name + "  " + SizeText(p.FileSize) + " → " + SizeText(outSize) +
                          "  省 " + ratio.ToString("0") + "%  " + plan.Desc +
                          "  用时 " + FormatElapsed(elapsed);
            _okCount++;
            _savedBytes += saved;
            Ui(delegate { AppendLine(line); });
        }

        private static string FormatElapsed(double sec)
        {
            if (sec < 60) return Math.Ceiling(sec).ToString("0") + "秒";
            if (sec < 3600) return TimeSpan.FromSeconds(sec).ToString(@"mm\:ss");
            return TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss");
        }

        private void AddSkip(string name, string reason)
        {
            _skipCount++;
            Ui(delegate { AppendLine("[跳过] " + name + "  " + reason); });
        }

        private static string SizeText(long bytes)
        {
            double gb = 1024.0 * 1024.0 * 1024.0;
            double mb = 1024.0 * 1024.0;
            if (bytes >= gb) return (bytes / gb).ToString("0.00") + " GB";
            if (bytes >= mb) return (bytes / mb).ToString("0.0") + " MB";
            return (bytes / 1024.0).ToString("0") + " KB";
        }

        private void Finish()
        {
            Ui(delegate
            {
                _bar.Style = ProgressBarStyle.Blocks;
                _lblStatus.Text = _cancel ? "已取消" : "全部完成";
                if (!_cancel) _bar.Value = 100;
                _btnCancel.Text = "关闭";
                _btnCancel.Enabled = true;
                _finished = true;
                if (_lastOutputDir != null) _btnOpen.Visible = true;
                AppendLine("");
                AppendLine("---- 汇总：完成 " + _okCount + " 个，跳过 " + _skipCount + " 个" +
                           (_savedBytes > 0 ? "，共节省 " + SizeText(_savedBytes) : "") + " ----");

                if (_autoExit)
                {
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                    t.Interval = 800;
                    t.Tick += delegate { t.Stop(); t.Dispose(); Close(); };
                    t.Start();
                }
            });
        }

        private void AppendLine(string text)
        {
            _txtLog.AppendText(text + Environment.NewLine);
        }

        private void Ui(MethodInvoker action)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            }
            catch { }
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (_worker != null && _worker.IsAlive)
            {
                if (!_cancel)
                {
                    DialogResult r = MessageBox.Show(this, "正在转换，确定要中止并退出吗？", "确认",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (r != DialogResult.Yes)
                    {
                        e.Cancel = true;
                        return;
                    }
                    _cancel = true;
                }
                _worker.Join(2000);
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mode = "compat";
            bool autoExit = false;
            List<string> files = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.Equals("--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    mode = args[++i].ToLowerInvariant();
                }
                else if (a.StartsWith("--mode=", StringComparison.OrdinalIgnoreCase))
                {
                    mode = a.Substring(7).ToLowerInvariant();
                }
                else if (a.Equals("--autoexit", StringComparison.OrdinalIgnoreCase))
                {
                    autoExit = true;
                }
                else if (!a.StartsWith("--"))
                {
                    files.Add(a);
                }
            }

            bool minMode = mode == "min" || mode == "small" || mode == "smallest";

            Ff.Resolve();

            Application.Run(new MainForm(files, minMode, autoExit));
        }
    }
}
