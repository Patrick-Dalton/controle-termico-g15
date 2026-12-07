// Controle Térmico G15 — controlador de ventoinhas e monitor de temperatura
// para o Dell G15 5520, usando a interface WMI da Dell (AWCCWmiMethodFunction).
// Desenvolvido por Patrick Dalton de França. Licença MIT.
// Compilar com build.ps1 (usa o csc do .NET Framework, já presente no Windows).
// Projeto independente, sem vínculo com a Dell Inc.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;

[assembly: AssemblyTitle("Controle Térmico G15")]
[assembly: AssemblyDescription("Monitor de temperatura e controle de ventoinhas para o Dell G15 5520")]
[assembly: AssemblyCompany("Patrick Dalton de França")]
[assembly: AssemblyProduct("Controle Térmico G15")]
[assembly: AssemblyCopyright("© 2026 Patrick Dalton de França — Licença MIT")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]

namespace G15Fan
{
    // ------------------------------------------------------------------
    // Acesso à BIOS via WMI
    // ------------------------------------------------------------------
    class Awcc
    {
        public const uint MODE_CUSTOM = 0x00;
        public const uint MODE_BALANCED = 0x97;
        public const uint MODE_BALANCED_USTT = 0xA0;
        public const uint MODE_GMODE = 0xAB;

        readonly ManagementObject obj;
        uint balancedMode = MODE_BALANCED;
        bool balancedProbed;

        public Awcc()
        {
            var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AWCCWmiMethodFunction");
            foreach (ManagementObject o in searcher.Get()) { obj = o; break; }
            if (obj == null) throw new Exception("Interface térmica da Dell (AWCCWmiMethodFunction) não encontrada.");
        }

        public uint? Call(string method, uint arg)
        {
            ManagementBaseObject inp = obj.GetMethodParameters(method);
            inp["arg2"] = arg;
            ManagementBaseObject outp = obj.InvokeMethod(method, inp, null);
            if (outp == null) return null;
            object r = outp["argr"];
            if (r == null) return null;
            uint v = Convert.ToUInt32(r);
            if (v == 0xFFFFFFFF) return null;
            return v;
        }

        static uint Pack(uint op, uint a, uint b)
        {
            return ((b & 0xFF) << 16) | ((a & 0xFF) << 8) | (op & 0xFF);
        }

        int Info(uint op, int id)
        {
            try
            {
                uint? v = Call("Thermal_Information", Pack(op, (uint)id, 0));
                return v.HasValue ? (int)v.Value : -1;
            }
            catch { return -1; }
        }

        public int SensorTemp(int sensorId) { return Info(4, sensorId); }
        public int FanRpm(int fanId) { return Info(5, fanId); }
        public int FanPercent(int fanId) { return Info(6, fanId); }

        // Descobre as ventoinhas (ids 0x31..0x63) e os sensores ligados a cada uma.
        public List<FanInfo> DiscoverFans()
        {
            var list = new List<FanInfo>();
            for (int fan = 0x31; fan <= 0x63; fan++)
            {
                uint? count;
                try { count = Call("GetFanSensors", Pack(1, (uint)fan, 0)); } catch { count = null; }
                if (!count.HasValue || count.Value == 0 || count.Value > 16) continue;
                var info = new FanInfo { Id = fan };
                for (uint i = 0; i < count.Value; i++)
                {
                    uint? s;
                    try { s = Call("GetFanSensors", Pack(2, (uint)fan, i)); } catch { s = null; }
                    if (s.HasValue && s.Value >= 0x01 && s.Value <= 0x30) info.Sensors.Add((int)s.Value);
                }
                list.Add(info);
            }
            return list;
        }

        public bool SetMode(uint mode)
        {
            try
            {
                uint? v = Call("Thermal_Control", Pack(1, mode, 0));
                return v.HasValue && v.Value == 0;
            }
            catch { return false; }
        }

        // Devolve o controle à BIOS (modo Equilibrado). Alguns modelos usam 0xA0, outros 0x97.
        public bool SetBalanced()
        {
            if (!balancedProbed)
            {
                balancedProbed = true;
                if (SetMode(MODE_BALANCED_USTT)) { balancedMode = MODE_BALANCED_USTT; return true; }
            }
            return SetMode(balancedMode);
        }

        public bool SetFanBoost(int fanId, int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            try
            {
                uint? v = Call("Thermal_Control", Pack(2, (uint)fanId, (uint)percent));
                return v.HasValue && v.Value == 0;
            }
            catch { return false; }
        }
    }

    class FanInfo
    {
        public int Id;
        public List<int> Sensors = new List<int>();
        public string Name = "";
        public int Temp = -1, Rpm = -1, Pct = -1;
        public int AppliedBoost = -1;
    }

    // ------------------------------------------------------------------
    // Perfis de curva e o controlador inteligente
    // ------------------------------------------------------------------
    class Profile
    {
        public string Name;
        public double[] T, P;
        public Profile(string name, double[] t, double[] p) { Name = name; T = t; P = p; }

        // Interpolação linear: temperatura (°C) -> reforço da ventoinha (%)
        public double Eval(double temp)
        {
            if (temp <= T[0]) return P[0];
            for (int i = 1; i < T.Length; i++)
                if (temp <= T[i]) return P[i - 1] + (P[i] - P[i - 1]) * (temp - T[i - 1]) / (T[i] - T[i - 1]);
            return P[P.Length - 1];
        }

        public static readonly Profile[] All =
        {
            new Profile("Silencioso",  new double[] { 55, 65, 75, 82, 88 }, new double[] { 0, 10, 30, 60, 100 }),
            new Profile("Equilibrado", new double[] { 50, 60, 70, 78, 86 }, new double[] { 0, 20, 45, 75, 100 }),
            new Profile("Desempenho",  new double[] { 45, 55, 65, 75, 82 }, new double[] { 15, 35, 60, 85, 100 }),
        };
    }

    public class SmartController
    {
        public const double EmergencyOn = 93;   // acima disso: ventoinhas no máximo
        public const double EmergencyOff = 83;  // só sai da emergência quando esfriar até aqui
        public const double Hysteresis = 4;     // margem para não ficar "sobe e desce"
        public const double CalmSeconds = 10;   // tempo estável antes de começar a reduzir
        public const double StepUp = 25;        // % máximo de aumento por segundo
        public const double StepDown = 3;       // % máximo de redução por segundo
        public const double LookAhead = 8;      // segundos de previsão pela tendência

        internal Profile Profile = Profile.All[1];
        readonly List<KeyValuePair<DateTime, double>> hist = new List<KeyValuePair<DateTime, double>>();
        double current = -1;
        DateTime? calmSince;

        public bool Emergency;
        public double Slope, Predicted;
        public string Reason = "";

        public void Reset() { current = -1; calmSince = null; Emergency = false; hist.Clear(); }

        public int Update(double temp, DateTime now)
        {
            hist.Add(new KeyValuePair<DateTime, double>(now, temp));
            while (hist.Count > 0 && (now - hist[0].Key).TotalSeconds > 15) hist.RemoveAt(0);

            Slope = ComputeSlope(now);
            double rise = Math.Max(0, Slope) * LookAhead;
            if (rise > 10) rise = 10;
            Predicted = temp + rise;

            if (!Emergency && temp >= EmergencyOn) Emergency = true;
            else if (Emergency && temp <= EmergencyOff) Emergency = false;

            if (Emergency)
            {
                current = 100; calmSince = null;
                Reason = "EMERGÊNCIA: temperatura alta, ventoinhas no máximo";
                return 100;
            }

            double target = Profile.Eval(Predicted);
            if (current < 0)
            {
                current = target;
                Reason = "Iniciando controle automático";
            }
            else if (target > current + 0.5)
            {
                current = Math.Min(target, current + StepUp);
                calmSince = null;
                Reason = rise > 1 ? "Temperatura subindo: antecipando e acelerando" : "Aquecendo: acelerando";
            }
            else if (Slope > 0.05)
            {
                calmSince = null;
                Reason = "Ainda aquecendo: mantendo as ventoinhas";
            }
            else
            {
                double down = Profile.Eval(temp + Hysteresis);
                if (down < current - 0.5)
                {
                    if (calmSince == null) calmSince = now;
                    double s = (now - calmSince.Value).TotalSeconds;
                    if (s >= CalmSeconds)
                    {
                        current = Math.Max(down, current - StepDown);
                        Reason = "Esfriando: reduzindo aos poucos";
                    }
                    else Reason = "Estável (reduz em " + Math.Ceiling(CalmSeconds - s) + " s se continuar assim)";
                }
                else { calmSince = null; Reason = "Estável"; }
            }
            return (int)Math.Round(current);
        }

        double ComputeSlope(DateTime now)
        {
            if (hist.Count < 3) return 0;
            double n = hist.Count, sx = 0, sy = 0, sxx = 0, sxy = 0;
            foreach (var h in hist)
            {
                double x = (h.Key - now).TotalSeconds;
                sx += x; sy += h.Value; sxx += x * x; sxy += x * h.Value;
            }
            double d = n * sxx - sx * sx;
            if (Math.Abs(d) < 1e-9) return 0;
            return (n * sxy - sx * sy) / d;
        }
    }

    // ------------------------------------------------------------------
    // Configuração salva em %APPDATA%\G15Fan\config.txt
    // ------------------------------------------------------------------
    class Config
    {
        public string Mode = "auto";
        public int Profile = 1;
        public int Manual = 40;
        public bool Nvidia = false;
        public string Widget = "off";          // off | float | overlay
        public int WidgetX = -1, WidgetY = -1;
        public int WidgetOpacity = 95;
        public bool WidgetExpanded = false;
        public bool TutorialSeen = false;

        public static string DirOverride;   // modo --demo: configuração separada
        static string Dir { get { return DirOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "G15Fan"); } }
        static string FilePath { get { return Path.Combine(Dir, "config.txt"); } }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                    if (k == "mode") c.Mode = v;
                    else if (k == "profile") int.TryParse(v, out c.Profile);
                    else if (k == "manual") int.TryParse(v, out c.Manual);
                    else if (k == "nvidia") c.Nvidia = v == "1";
                    else if (k == "widget") c.Widget = v;
                    else if (k == "widgetx") int.TryParse(v, out c.WidgetX);
                    else if (k == "widgety") int.TryParse(v, out c.WidgetY);
                    else if (k == "widgetopacity") int.TryParse(v, out c.WidgetOpacity);
                    else if (k == "widgetexpanded") c.WidgetExpanded = v == "1";
                    else if (k == "tutorial") c.TutorialSeen = v == "1";
                }
            }
            catch { }
            if (c.Profile < 0 || c.Profile >= G15Fan.Profile.All.Length) c.Profile = 1;
            if (c.Manual < 0 || c.Manual > 100) c.Manual = 40;
            if (c.Widget != "off" && c.Widget != "float" && c.Widget != "overlay") c.Widget = "off";
            if (c.WidgetOpacity < 50 || c.WidgetOpacity > 100) c.WidgetOpacity = 95;
            if (c.Mode != "auto" && c.Mode != "manual" && c.Mode != "balanced" && c.Mode != "gmode") c.Mode = "auto";
            return c;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[] { "mode=" + Mode, "profile=" + Profile, "manual=" + Manual, "nvidia=" + (Nvidia ? "1" : "0"),
                    "widget=" + Widget, "widgetx=" + WidgetX, "widgety=" + WidgetY, "widgetopacity=" + WidgetOpacity, "widgetexpanded=" + (WidgetExpanded ? "1" : "0"), "tutorial=" + (TutorialSeen ? "1" : "0") });
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Leitura opcional da GPU pelo driver NVIDIA (pode acordar a GPU dedicada)
    // ------------------------------------------------------------------
    class NvidiaReader
    {
        volatile int temp = -1;
        public volatile bool Enabled;
        string exe;

        public int Temp { get { return Enabled ? temp : -1; } }
        public bool Available { get { return exe != null; } }

        public void Start()
        {
            string p = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (File.Exists(p)) exe = p;
            var th = new Thread(Loop) { IsBackground = true };
            th.Start();
        }

        void Loop()
        {
            while (true)
            {
                if (Enabled && exe != null)
                {
                    try
                    {
                        var psi = new ProcessStartInfo(exe, "--query-gpu=temperature.gpu --format=csv,noheader,nounits")
                        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                        using (var p = Process.Start(psi))
                        {
                            string o = p.StandardOutput.ReadToEnd();
                            p.WaitForExit(3000);
                            int t;
                            temp = int.TryParse(o.Trim().Split('\n')[0].Trim(), out t) ? t : -1;
                        }
                    }
                    catch { temp = -1; }
                }
                else temp = -1;
                Thread.Sleep(3000);
            }
        }
    }

    // ------------------------------------------------------------------
    // Visual moderno: cores, formas e controles desenhados à mão
    // ------------------------------------------------------------------
    static class Ui
    {
        public static readonly Color Bg = ColorTranslator.FromHtml("#101114");
        public static readonly Color Header = Bg;
        public static readonly Color Card = ColorTranslator.FromHtml("#181A1F");
        public static readonly Color Card2 = ColorTranslator.FromHtml("#20232A");
        public static readonly Color Hover = ColorTranslator.FromHtml("#272B33");
        public static readonly Color Line = ColorTranslator.FromHtml("#2A2D35");
        public static readonly Color Fg = ColorTranslator.FromHtml("#F2F3F5");
        public static readonly Color Dim = ColorTranslator.FromHtml("#9297A2");
        public static readonly Color Disabled = ColorTranslator.FromHtml("#555B66");
        public static readonly Color Accent = ColorTranslator.FromHtml("#FF7A24");
        public static readonly Color AccentSoft = ColorTranslator.FromHtml("#FF9A55");
        public static readonly Color AccentTint = Color.FromArgb(52, 38, 32);   // #FF7A24 a ~10% sobre a superfície
        public static readonly Color Good = ColorTranslator.FromHtml("#35C98A");
        public static readonly Color Warn = ColorTranslator.FromHtml("#F4B942");
        public static readonly Color Hot = ColorTranslator.FromHtml("#F05252");
        public static readonly Color Blue = ColorTranslator.FromHtml("#579BFF");

        static string Family(string preferred)
        {
            foreach (var ff in FontFamily.Families) if (ff.Name == preferred) return preferred;
            return "Segoe UI";
        }
        static readonly string Display = Family("Segoe UI Variable Display");
        static readonly string TextFam = Family("Segoe UI Variable Text");

        public static readonly Font FGauge = new Font(Display, 22f, FontStyle.Bold);
        public static readonly Font FGaugeUnit = new Font(TextFam, 8f, FontStyle.Regular);
        public static readonly Font FAppTitle = new Font(Display, 13.5f, FontStyle.Bold);
        public static readonly Font FTitle = new Font(TextFam, 8.25f, FontStyle.Bold);
        public static readonly Font FValue = new Font(Display, 13f, FontStyle.Bold);
        public static readonly Font FBody = new Font(TextFam, 9.5f, FontStyle.Regular);
        public static readonly Font FBodyBold = new Font(TextFam, 9.5f, FontStyle.Bold);
        public static readonly Font FSmall = new Font(TextFam, 8f, FontStyle.Regular);
        public static readonly Font FCaption = new Font(TextFam, 7.75f, FontStyle.Bold);

        public static void DrawCard(Graphics g, RectangleF r, float rad)
        {
            using (var p = Round(r, rad))
            {
                using (var b = new SolidBrush(Card)) g.FillPath(b, p);
                using (var pen = new Pen(Line)) g.DrawPath(pen, p);
            }
        }
        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Color c, RectangleF r, float rad)
        {
            using (var p = Round(r, rad)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static Color TempColor(int t)
        {
            if (t < 0) return Dim;
            if (t < 70) return Good;
            if (t < 85) return Warn;
            return Hot;
        }
    }

    abstract class UiControl : Control
    {
        protected UiControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Ui.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            Draw(g);
        }

        protected abstract void Draw(Graphics g);

        protected static void DrawText(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v)
        {
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = h, LineAlignment = v, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(s, f, b, r, sf);
        }

        protected const StringAlignment Near = StringAlignment.Near, Center = StringAlignment.Center, Far = StringAlignment.Far;
    }

    // Cartão de ventoinha com medidor circular
    class FanCard : UiControl
    {
        public string Title = "";
        public int Temp = -1, Rpm = -1, Pct = -1, Boost = -1;
        float shown = -1;

        // Aproxima o valor mostrado do valor real (animação suave). Retorna true se mudou.
        public bool Animate()
        {
            if (Temp <= 0) { if (shown != -1) { shown = -1; return true; } return false; }
            if (shown < 0) { shown = Temp; return true; }
            float d = Temp - shown;
            if (Math.Abs(d) < 0.05f) { if (shown != Temp) { shown = Temp; return true; } return false; }
            shown += d * 0.18f;
            return true;
        }

        protected override void Draw(Graphics g)
        {
            Ui.DrawCard(g, new RectangleF(0, 0, Width - 1, Height - 1), 14);
            float s = Height - 32;
            var gr = new RectangleF(18, 16, s, s);
            float pw = Math.Max(6f, s / 11f);
            using (var pen = new Pen(Ui.Line, pw) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(pen, gr, 135, 270);
            if (shown > 0)
            {
                float frac = Math.Max(0.01f, Math.Min(1f, (shown - 30) / 70f));
                Color tc = Ui.TempColor((int)Math.Round(shown));
                for (int k = 3; k >= 1; k--)   // brilho suave atrás do arco
                    using (var glow = new Pen(Color.FromArgb(14, tc), pw + k * 6) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(glow, gr, 135, 270 * frac);
                using (var pen = new Pen(tc, pw) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, gr, 135, 270 * frac);
            }
            DrawText(g, shown > 0 ? (int)Math.Round(shown) + "°" : "--", Ui.FGauge, Ui.Fg, new RectangleF(gr.X, gr.Y - 4, gr.Width, gr.Height), Center, Center);
            DrawText(g, "°C", Ui.FGaugeUnit, Ui.Dim, new RectangleF(gr.X, gr.Bottom - 26, gr.Width, 18), Center, Center);

            float x = gr.Right + 18, w = Width - x - 16;
            DrawText(g, Title, Ui.FTitle, Ui.Dim, new RectangleF(x, 18, w, 20), Near, Center);
            string rpmText = Rpm >= 0 ? Rpm.ToString("N0") + " RPM" : "-- RPM";
            if (g.MeasureString(rpmText, Ui.FValue).Width <= w)
                DrawText(g, rpmText, Ui.FValue, Ui.Fg, new RectangleF(x, 40, w, 30), Near, Center);
            else
                using (var small = new Font(Ui.FValue.FontFamily, Ui.FValue.Size * 0.8f, Ui.FValue.Style))   // não corta "RPM" em telas com zoom
                    DrawText(g, rpmText, small, Ui.Fg, new RectangleF(x, 40, w, 30), Near, Center);

            int pct = Pct >= 0 ? Pct : (Rpm > 0 ? Math.Min(100, Rpm * 100 / 5500) : 0);
            DrawText(g, "velocidade", Ui.FSmall, Ui.Dim, new RectangleF(x, 76, w * 0.6f, 16), Near, Center);
            DrawText(g, pct + "%", Ui.FSmall, Ui.Fg, new RectangleF(x, 76, w, 16), Far, Center);
            var bar = new RectangleF(x, 96, w, 6);
            Ui.FillRound(g, Ui.Card2, bar, 3);
            if (pct > 0) Ui.FillRound(g, Ui.Accent, new RectangleF(bar.X, bar.Y, Math.Max(6, bar.Width * pct / 100f), bar.Height), 3);
            DrawText(g, Boost >= 0 ? "reforço " + Boost + "%" : "controle da BIOS", Ui.FSmall, Ui.Dim, new RectangleF(x, 108, w, 16), Near, Center);
        }
    }

    // Caixa de status (o que o controlador está fazendo)
    class InfoBox : UiControl
    {
        public string Line1 = "", Line2 = "";
        public Color Line2Color = Ui.Good;

        protected override void Draw(Graphics g)
        {
            Ui.DrawCard(g, new RectangleF(0, 0, Width - 1, Height - 1), 11);
            using (var b = new SolidBrush(Line2Color)) g.FillEllipse(b, 16, 14, 9, 9);
            DrawText(g, Line2, Ui.FBodyBold, Line2Color, new RectangleF(32, 7, Width - 44, 22), Near, Center);
            DrawText(g, Line1, Ui.FSmall, Ui.Dim, new RectangleF(32, 29, Width - 44, 18), Near, Center);
        }
    }

    // Seletor em "pílulas"
    class Segmented : UiControl
    {
        public string[] Items = new string[0];
        public bool Dimmed;
        public event EventHandler Changed;
        int sel, hover = -1;

        public Segmented() { Cursor = Cursors.Hand; }

        public int Selected { get { return sel; } set { if (sel != value) { sel = value; Invalidate(); } } }

        int IndexAt(int x)
        {
            if (Items.Length == 0) return -1;
            int i = (int)((x - 4) / ((Width - 8f) / Items.Length));
            return i < 0 || i >= Items.Length ? -1 : i;
        }

        protected override void Draw(Graphics g)
        {
            Ui.FillRound(g, Ui.Card2, new RectangleF(0, 0, Width - 1, Height - 1), Height / 2f);
            if (Items.Length == 0) return;
            float sw = (Width - 8f) / Items.Length;
            for (int i = 0; i < Items.Length; i++)
            {
                var r = new RectangleF(4 + i * sw, 4, sw - 2, Height - 9);
                Color text = Ui.Dim;
                if (i == sel)
                {
                    using (var p = Ui.Round(r, r.Height / 2f))
                    {
                        using (var b = new SolidBrush(Dimmed ? Ui.Hover : Ui.AccentTint)) g.FillPath(b, p);
                        if (!Dimmed) using (var pen = new Pen(Color.FromArgb(90, Ui.Accent))) g.DrawPath(pen, p);
                    }
                    text = Dimmed ? Ui.Dim : Ui.AccentSoft;
                }
                else if (i == hover)
                {
                    Ui.FillRound(g, Ui.Hover, r, r.Height / 2f);
                    text = Ui.Fg;
                }
                DrawText(g, Items[i], i == sel ? Ui.FBodyBold : Ui.FBody, text, r, Center, Center);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = IndexAt(e.X); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int i = IndexAt(e.X);
            if (i < 0 || i == sel) return;
            Selected = i;
            if (Changed != null) Changed(this, EventArgs.Empty);
        }
    }

    // Slider arredondado
    class Slider : UiControl
    {
        int val;
        bool drag;
        public bool Dimmed;
        public event EventHandler Changed;

        public Slider() { Cursor = Cursors.Hand; }

        public int Value { get { return val; } set { int v = Math.Max(0, Math.Min(100, value)); if (v != val) { val = v; Invalidate(); } } }

        protected override void Draw(Graphics g)
        {
            float cy = Height / 2f, x0 = 10, w = Width - 20;
            Ui.FillRound(g, Ui.Card2, new RectangleF(x0, cy - 3, w, 6), 3);
            float px = x0 + w * val / 100f;
            Color c = Dimmed ? Ui.Disabled : Ui.Accent;
            if (val > 0) Ui.FillRound(g, c, new RectangleF(x0, cy - 3, px - x0, 6), 3);
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, px - 9, cy - 9, 18, 18);
            using (var p = new Pen(c, 3)) g.DrawEllipse(p, px - 8, cy - 8, 16, 16);
        }

        void SetFrom(int x)
        {
            int v = (int)Math.Round((x - 10) * 100.0 / Math.Max(1, Width - 20));
            v = Math.Max(0, Math.Min(100, v));
            if (v == val) return;
            Value = v;
            if (Changed != null) Changed(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { drag = true; SetFrom(e.X); } }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (drag) SetFrom(e.X); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); drag = false; }
    }

    // Interruptor liga/desliga
    class Toggle : UiControl
    {
        bool on;
        public string Label = "";
        public event EventHandler Changed;

        public Toggle() { Cursor = Cursors.Hand; }

        public bool On { get { return on; } set { if (on != value) { on = value; Invalidate(); } } }

        protected override void Draw(Graphics g)
        {
            var r = new RectangleF(0, (Height - 20) / 2f, 38, 20);
            Ui.FillRound(g, on ? Ui.Accent : Ui.Hover, r, 10);
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, on ? r.Right - 17 : r.X + 3, r.Y + 3, 14, 14);
            DrawText(g, Label, Ui.FBody, Ui.Fg, new RectangleF(50, 0, Width - 50, Height), Near, Center);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            On = !On;
            if (Changed != null) Changed(this, EventArgs.Empty);
        }
    }

    // Gráfico de histórico
    class GraphPanel : UiControl
    {
        public readonly List<double> Temps = new List<double>();
        public readonly List<double> Boosts = new List<double>();
        public const int Max = 180;

        public void Add(double t, double b)
        {
            Temps.Add(t); Boosts.Add(b);
            while (Temps.Count > Max) { Temps.RemoveAt(0); Boosts.RemoveAt(0); }
            Invalidate();
        }

        protected override void Draw(Graphics g)
        {
            Ui.DrawCard(g, new RectangleF(0, 0, Width - 1, Height - 1), 14);
            float left = 40, top = 30, right = Width - 14, bottom = Height - 14;
            float plotW = right - left, plotH = bottom - top;
            const double tMin = 30, tMax = 100;

            DrawText(g, "HISTÓRICO • 3 MIN", Ui.FCaption, Ui.Dim, new RectangleF(16, 8, 200, 16), Near, Center);
            using (var b = new SolidBrush(Ui.Accent)) g.FillEllipse(b, Width - 250, 13, 8, 8);
            DrawText(g, "temperatura", Ui.FSmall, Ui.Dim, new RectangleF(Width - 238, 8, 90, 18), Near, Center);
            using (var b = new SolidBrush(Ui.Blue)) g.FillEllipse(b, Width - 140, 13, 8, 8);
            DrawText(g, "reforço ventoinha", Ui.FSmall, Ui.Dim, new RectangleF(Width - 128, 8, 120, 18), Near, Center);

            using (var grid = new Pen(Color.FromArgb(30, 33, 39)))
            {
                foreach (int t in new[] { 40, 60, 80, 100 })
                {
                    float y = (float)(bottom - (t - tMin) / (tMax - tMin) * plotH);
                    g.DrawLine(grid, left, y, right, y);
                    DrawText(g, t + "°", Ui.FSmall, Ui.Dim, new RectangleF(6, y - 9, 30, 18), Far, Center);
                }
            }
            float ye = (float)(bottom - (SmartController.EmergencyOn - tMin) / (tMax - tMin) * plotH);
            using (var ep = new Pen(Color.FromArgb(120, 245, 72, 62)) { DashStyle = DashStyle.Dash })
                g.DrawLine(ep, left, ye, right, ye);

            Series(g, Boosts, 0, 100, Ui.Blue, false, left, top, plotW, plotH);
            Series(g, Temps, tMin, tMax, Ui.Accent, true, left, top, plotW, plotH);
        }

        static void Series(Graphics g, List<double> data, double min, double max, Color c, bool fill, float left, float top, float w, float h)
        {
            var pts = new List<PointF>();
            for (int i = 0; i < data.Count; i++)
            {
                if (data[i] < 0) continue;
                double v = Math.Max(min, Math.Min(max, data[i]));
                float x = left + w * (Max - data.Count + i) / (Max - 1);
                float y = (float)(top + h - (v - min) / (max - min) * h);
                pts.Add(new PointF(x, y));
            }
            if (pts.Count < 2) return;
            if (fill)
            {
                var area = new List<PointF>(pts);
                area.Add(new PointF(pts[pts.Count - 1].X, top + h));
                area.Add(new PointF(pts[0].X, top + h));
                using (var br = new LinearGradientBrush(new RectangleF(left, top, w, h), Color.FromArgb(90, c), Color.FromArgb(0, c), 90f))
                    g.FillPolygon(br, area.ToArray());
            }
            using (var pen = new Pen(c, 1.8f) { LineJoin = LineJoin.Round }) g.DrawCurve(pen, pts.ToArray(), 0.4f);
        }
    }

    // ------------------------------------------------------------------
    // Tutorial: escurece a janela, destaca uma parte de cada vez e explica.
    // ------------------------------------------------------------------
    class TutorialOverlay : UiControl
    {
        public class Step
        {
            public string Title, Text;
            public Rectangle Target;
            public Step(string title, string text, Rectangle target) { Title = title; Text = text; Target = target; }
        }

        readonly List<Step> steps;
        readonly Bitmap snapshot;
        int idx;
        Rectangle btnNext, btnBack, btnSkip;
        int hover = -1;
        public event EventHandler Finished;

        public TutorialOverlay(List<Step> steps, Bitmap snapshot)
        {
            this.steps = steps;
            this.snapshot = snapshot;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && snapshot != null) snapshot.Dispose();
            base.Dispose(disposing);
        }

        public void GoTo(int i) { idx = Math.Max(0, Math.Min(steps.Count - 1, i)); Invalidate(); }

        public void SaveImage(string png)
        {
            using (var bmp = new Bitmap(Width, Height))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                Draw(g);
                bmp.Save(png);
            }
        }

        protected override void Draw(Graphics g)
        {
            if (snapshot != null) g.DrawImage(snapshot, 0, 0);
            var s = steps[idx];
            bool hasTarget = !s.Target.IsEmpty;
            var hole = hasTarget ? Rectangle.Inflate(s.Target, 6, 6) : Rectangle.Empty;

            using (var dim = new Region(new Rectangle(0, 0, Width, Height)))
            {
                if (hasTarget) using (var hp = Ui.Round(hole, 14)) dim.Exclude(hp);
                using (var b = new SolidBrush(Color.FromArgb(200, 8, 9, 11))) g.FillRegion(b, dim);
            }
            if (hasTarget)
                using (var hp = Ui.Round(hole, 14))
                using (var pen = new Pen(Ui.Accent, 2f)) g.DrawPath(pen, hp);

            // cartão do passo
            int cw = 450, ch = 214;
            int cy;
            if (!hasTarget) cy = (Height - ch) / 2;
            else if (hole.Top + hole.Height / 2 < Height / 2) cy = Math.Min(Height - ch - 16, hole.Bottom + 14);
            else cy = Math.Max(16, hole.Top - ch - 14);
            var card = new Rectangle((Width - cw) / 2, cy, cw, ch);
            using (var p = Ui.Round(card, 14))
            {
                using (var b = new SolidBrush(Ui.Card)) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(120, Ui.Accent))) g.DrawPath(pen, p);
            }

            DrawText(g, "PASSO " + (idx + 1) + " DE " + steps.Count, Ui.FCaption, Ui.AccentSoft, new RectangleF(card.X + 20, card.Y + 14, 200, 16), Near, Center);
            DrawText(g, s.Title, Ui.FValue, Ui.Fg, new RectangleF(card.X + 20, card.Y + 32, cw - 40, 28), Near, Center);
            using (var b = new SolidBrush(Ui.Dim))
            using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisWord })
                g.DrawString(s.Text, Ui.FBody, b, new RectangleF(card.X + 20, card.Y + 64, cw - 40, 98), sf);

            // indicadores de passo
            for (int i = 0; i < steps.Count; i++)
            {
                float x = card.X + 20 + i * 14;
                using (var b = new SolidBrush(i == idx ? Ui.Accent : Ui.Hover))
                    g.FillEllipse(b, x, card.Bottom - 30, i == idx ? 9 : 7, i == idx ? 9 : 7);
            }

            // botões
            bool last = idx == steps.Count - 1;
            btnNext = new Rectangle(card.Right - 20 - 104, card.Bottom - 44, 104, 32);
            btnBack = idx > 0 ? new Rectangle(btnNext.X - 8 - 80, btnNext.Y, 80, 32) : Rectangle.Empty;
            btnSkip = last ? Rectangle.Empty : new Rectangle(card.X + 20 + steps.Count * 14 + 10, btnNext.Y, 60, 32);

            using (var p = Ui.Round(btnNext, 10))
            using (var b = new SolidBrush(hover == 0 ? Ui.AccentSoft : Ui.Accent)) g.FillPath(b, p);
            DrawText(g, last ? "Começar" : "Próximo", Ui.FBodyBold, Color.White, btnNext, Center, Center);
            if (!btnBack.IsEmpty)
            {
                Ui.FillRound(g, hover == 1 ? Ui.Hover : Ui.Card2, btnBack, 10);
                DrawText(g, "Voltar", Ui.FBody, Ui.Fg, btnBack, Center, Center);
            }
            if (!btnSkip.IsEmpty)
                DrawText(g, "Pular", Ui.FBody, hover == 2 ? Ui.Fg : Ui.Dim, btnSkip, Near, Center);
        }

        int HitTest(Point p)
        {
            if (btnNext.Contains(p)) return 0;
            if (!btnBack.IsEmpty && btnBack.Contains(p)) return 1;
            if (!btnSkip.IsEmpty && btnSkip.Contains(p)) return 2;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int h = HitTest(e.Location);
            if (h == 0) { if (idx == steps.Count - 1) Finish(); else GoTo(idx + 1); }
            else if (h == 1) GoTo(idx - 1);
            else if (h == 2) Finish();
        }

        public void Finish() { if (Finished != null) Finished(this, EventArgs.Empty); }
    }

    // ------------------------------------------------------------------
    // Janela principal
    // ------------------------------------------------------------------
    class MainForm : Form
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        static readonly string[] ModeKeys = { "auto", "manual", "balanced", "gmode" };
        const int HeaderH = 60;

        readonly Awcc awcc;
        readonly Config cfg = Config.Load();
        readonly SmartController ctrl = new SmartController();
        readonly NvidiaReader nvidia = new NvidiaReader();
        readonly List<FanInfo> fans;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        WidgetForm widget;

        readonly List<FanCard> cards = new List<FanCard>();
        InfoBox info;
        Segmented segMode, segProfile;
        Slider slider;
        Label lblSlider, lblStatus, lblProfileCap, lblManualCap;
        Label widgetBtn, infoBtn;
        TutorialOverlay tutorial;
        internal static bool PreviewMode;
        Toggle tgNvidia, tgStartup;
        GraphPanel graph;

        uint appliedMode = 0xFFFF;
        DateTime lastModeApply = DateTime.MinValue, lastBoostApply = DateTime.MinValue;
        int readFailures;
        bool fallback, reallyExit, warnedEmergency;
        Icon trayIconCurrent;

        public MainForm(Awcc awcc, List<FanInfo> fans, bool startInTray)
        {
            this.awcc = awcc;
            this.fans = fans;
            for (int i = 0; i < fans.Count; i++)
                fans[i].Name = i == 0 ? "CPU" : i == 1 ? "GPU" : "VENTOINHA " + (i + 1);

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Controle Térmico G15";
            BackColor = Ui.Bg; ForeColor = Ui.Fg;
            Font = Ui.FBody;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            DoubleBuffered = true;
            ClientSize = new Size(600, 676);
            StartPosition = FormStartPosition.CenterScreen;
            Icon = AppIcon();

            BuildHeader();
            BuildUi();
            widget = new WidgetForm(cfg, SelectMode, ShowFromTray);
            ctrl.Profile = Profile.All[cfg.Profile];
            nvidia.Enabled = cfg.Nvidia;
            nvidia.Start();

            tray.Text = "Controle Térmico G15";
            tray.Icon = AppIcon();
            tray.Visible = true;
            tray.DoubleClick += delegate { ShowFromTray(); };
            var menu = new ContextMenuStrip();
            ((ToolStripMenuItem)menu.Items.Add("Abrir", null, delegate { ShowFromTray(); })).ShortcutKeyDisplayString = "Ctrl+Alt+P";
            menu.Items.Add("Automático", null, delegate { SelectMode(0); });
            menu.Items.Add("BIOS Dell (Equilibrado)", null, delegate { SelectMode(2); });
            menu.Items.Add("G-Mode", null, delegate { SelectMode(3); });
            menu.Items.Add(new ToolStripSeparator());
            ((ToolStripMenuItem)menu.Items.Add("Widget flutuante", null, delegate { ApplyWidget("float", true); })).ShortcutKeyDisplayString = "Ctrl+Alt+W";
            ((ToolStripMenuItem)menu.Items.Add("Overlay para jogos", null, delegate { ApplyWidget("overlay", true); })).ShortcutKeyDisplayString = "Ctrl+Alt+O";
            menu.Items.Add("Ocultar widget", null, delegate { ApplyWidget("off", true); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair (devolve o controle à BIOS)", null, delegate { reallyExit = true; Close(); });
            tray.ContextMenuStrip = menu;

            if (cfg.Widget != "off") Load += delegate { ApplyWidget(cfg.Widget, false); };
            Shown += delegate { if (!cfg.TutorialSeen && !PreviewMode && Visible) BeginInvoke((MethodInvoker)StartTutorial); };
            timer.Interval = 1000;
            timer.Tick += delegate { Tick(); };
            timer.Start();

            var anim = new System.Windows.Forms.Timer { Interval = 16 };
            anim.Tick += delegate { if (!Visible) return; foreach (var cd in cards) if (cd.Animate()) cd.Invalidate(); };
            anim.Start();

            if (startInTray)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Load += delegate { Hide(); };
            }
            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized) { Hide(); ShowInTaskbar = false; }
            };
            Tick();
        }

        // Widget: off | float (flutuante) | overlay (por cima dos jogos, o mouse atravessa)
        void ApplyWidget(string w, bool save)
        {
            cfg.Widget = w;
            if (save) cfg.Save();
            if (w == "off") { widget.Hide(); return; }
            widget.SetOverlay(w == "overlay");
            if (!widget.Visible) widget.Show();
            Tick();
        }

        public void RenderWidgetPreview(string basePath)
        {
            widget.UpdateData(fans, cfg.Mode, "Estável", Ui.Good);
            widget.RenderTo(basePath + "_widget.png", false);
            widget.RenderTo(basePath + "_widget_exp.png", true);
        }

        public void BringToFrontFromOutside() { ShowFromTray(); TopMost = true; TopMost = false; }
        public void ExitFromOutside() { reallyExit = true; Close(); }

        void ShowFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            if (!cfg.TutorialSeen && !PreviewMode && tutorial == null) BeginInvoke((MethodInvoker)StartTutorial);
        }

        // ---------------- tutorial ----------------
        Rectangle BoundsOf(params Control[] list)
        {
            Rectangle r = Rectangle.Empty;
            foreach (var ctl in list)
            {
                if (ctl == null) continue;
                var b = RectangleToClient(ctl.RectangleToScreen(ctl.ClientRectangle));
                r = r.IsEmpty ? b : Rectangle.Union(r, b);
            }
            return r;
        }

        public void StartTutorial()
        {
            if (tutorial != null) return;
            if (!Visible) ShowFromTray();
            var snap = new Bitmap(ClientSize.Width, ClientSize.Height);
            DrawToBitmap(snap, new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));

            var cardCtls = new List<Control>(); foreach (var c in cards) cardCtls.Add(c);
            var steps = new List<TutorialOverlay.Step>
            {
                new TutorialOverlay.Step("Bem-vindo ao Controle Térmico G15",
                    "Este app mostra a temperatura do seu Dell G15 5520 e controla as ventoinhas direto pela BIOS, sem precisar do Alienware Command Center. São só 5 passos rápidos.",
                    Rectangle.Empty),
                new TutorialOverlay.Step("Temperaturas em tempo real",
                    "Os medidores mostram CPU e GPU: verde até 70 °C, amarelo até 85 °C e vermelho acima disso. Ao lado ficam o RPM e a velocidade de cada ventoinha.",
                    BoundsOf(cardCtls.ToArray())),
                new TutorialOverlay.Step("Escolha o modo",
                    "Automático é o recomendado: acelera antes de esquentar e reduz aos poucos. Em qualquer modo, acima de 93 °C as ventoinhas vão ao máximo por segurança.",
                    BoundsOf(segMode, segProfile)),
                new TutorialOverlay.Step("Widget e atalhos",
                    "Clique em Widget ou use Ctrl+Alt+W para o widget flutuante. Ctrl+Alt+O liga o overlay para jogos e Ctrl+Alt+P traz este painel de volta.",
                    BoundsOf(widgetBtn)),
                new TutorialOverlay.Step("Ele continua protegendo",
                    "O X só esconde a janela: o app segue rodando perto do relógio (setinha ^). Para sair de vez, botão direito no ícone → Sair. Este tutorial volta pelo botão ⓘ.",
                    BoundsOf(infoBtn)),
            };
            tutorial = new TutorialOverlay(steps, snap) { Left = 0, Top = 0, Width = ClientSize.Width, Height = ClientSize.Height };
            tutorial.Finished += delegate
            {
                Controls.Remove(tutorial);
                tutorial.Dispose();
                tutorial = null;
                if (!PreviewMode) { cfg.TutorialSeen = true; cfg.Save(); }
            };
            Controls.Add(tutorial);
            // Quando o app inicia escondido (perto do relógio), o WinForms não cria sozinho
            // a janela de controles adicionados depois: sem isso o tutorial só aparecia ao reabrir.
            if (!tutorial.IsHandleCreated) tutorial.CreateControl();
            tutorial.BringToFront();
            tutorial.Focus();        }

        public void RenderTutorialPreview(string basePath)
        {
            StartTutorial();
            foreach (int i in new[] { 0, 1, 3 })
            {
                tutorial.GoTo(i);
                Application.DoEvents();
                tutorial.SaveImage(basePath + "_tutorial" + (i + 1) + ".png");
            }
            tutorial.Finish();
        }

        Label Caption(string text, int x, int y, int w)
        {
            var l = new Label { Text = text, Left = x, Top = y, Width = w, Height = 16, ForeColor = Ui.Dim, BackColor = Ui.Bg, Font = Ui.FCaption };
            Controls.Add(l);
            return l;
        }

        void BuildUi()
        {
            int y = HeaderH + 4;

            // Cartões das ventoinhas
            int n = Math.Min(2, fans.Count);
            int cardW = n > 1 ? 274 : 560;
            for (int i = 0; i < n; i++)
            {
                var c = new FanCard { Left = 20 + i * 286, Top = y, Width = cardW, Height = 136, Title = fans[i].Name };
                Controls.Add(c);
                cards.Add(c);
            }
            if (fans.Count == 0)
            {
                var l = new Label { Text = "Nenhuma ventoinha detectada pela BIOS.", Left = 20, Top = y + 50, Width = 560, Height = 24, ForeColor = Ui.Hot, BackColor = Ui.Bg, Font = Ui.FBodyBold };
                Controls.Add(l);
            }
            y += 146;

            info = new InfoBox { Left = 20, Top = y, Width = 560, Height = 52 };
            Controls.Add(info);
            y += 64;

            Caption("MODO DE OPERAÇÃO", 22, y, 300);
            y += 20;
            segMode = new Segmented { Left = 20, Top = y, Width = 560, Height = 42, Items = new[] { "Automático", "Manual", "BIOS Dell", "G-Mode" } };
            int mi = Array.IndexOf(ModeKeys, cfg.Mode);
            segMode.Selected = mi < 0 ? 0 : mi;
            segMode.Changed += delegate { SelectMode(segMode.Selected); };
            Controls.Add(segMode);
            y += 52;

            lblProfileCap = Caption("PERFIL AUTOMÁTICO", 22, y + 12, 150);
            segProfile = new Segmented { Left = 170, Top = y, Width = 410, Height = 38, Items = new string[Profile.All.Length] };
            for (int i = 0; i < Profile.All.Length; i++) segProfile.Items[i] = Profile.All[i].Name;
            segProfile.Selected = cfg.Profile;
            segProfile.Changed += delegate
            {
                cfg.Profile = segProfile.Selected; cfg.Save();
                ctrl.Profile = Profile.All[cfg.Profile];
            };
            Controls.Add(segProfile);
            y += 46;

            lblManualCap = Caption("REFORÇO MANUAL", 22, y + 11, 150);
            slider = new Slider { Left = 162, Top = y, Width = 352, Height = 38, Value = cfg.Manual };
            lblSlider = new Label { Left = 514, Top = y + 9, Width = 66, Height = 20, ForeColor = Ui.Fg, BackColor = Ui.Bg, Font = Ui.FBodyBold, TextAlign = ContentAlignment.MiddleRight };
            slider.Changed += delegate
            {
                cfg.Manual = slider.Value; cfg.Save(); UpdateManualLabel();
                if (cfg.Mode == "manual") Tick();
            };
            Controls.Add(slider); Controls.Add(lblSlider);
            UpdateManualLabel();
            y += 48;

            tgNvidia = new Toggle { Left = 20, Top = y, Width = 560, Height = 26, Label = "Ler a GPU pelo driver NVIDIA (usa um pouco mais de bateria)", On = cfg.Nvidia };
            tgNvidia.Changed += delegate { cfg.Nvidia = tgNvidia.On; nvidia.Enabled = cfg.Nvidia; cfg.Save(); };
            Controls.Add(tgNvidia);
            y += 30;
            tgStartup = new Toggle { Left = 20, Top = y, Width = 560, Height = 26, Label = "Iniciar com o Windows (minimizado perto do relógio)", On = StartupTaskExists() };
            tgStartup.Changed += delegate { SetStartupTask(tgStartup.On); };
            Controls.Add(tgStartup);
            y += 38;

            graph = new GraphPanel { Left = 20, Top = y, Width = 560, Height = 128 };
            Controls.Add(graph);
            y += 136;

            lblStatus = new Label { Text = "Detectado: " + fans.Count + " ventoinha(s).", Left = 22, Top = y, Width = 200, Height = 18, ForeColor = Ui.Dim, BackColor = Ui.Bg, Font = Ui.FSmall };
            var credit = new Label { Text = "Desenvolvido por Patrick Dalton de França", Left = 220, Top = y, Width = 360, Height = 18, ForeColor = Ui.Accent, BackColor = Ui.Bg, Font = new Font("Segoe UI", 8.25f, FontStyle.Italic), TextAlign = ContentAlignment.TopRight };
            Controls.Add(lblStatus); Controls.Add(credit);

            UpdateModeVisuals();
        }

        void SelectMode(int index)
        {
            segMode.Selected = index;
            cfg.Mode = ModeKeys[index];
            cfg.Save();
            ctrl.Reset();
            appliedMode = 0xFFFF;
            foreach (var f in fans) f.AppliedBoost = -1;
            UpdateModeVisuals();
            Tick();
        }

        void UpdateModeVisuals()
        {
            segProfile.Dimmed = cfg.Mode != "auto";
            slider.Dimmed = cfg.Mode != "manual";
            lblProfileCap.ForeColor = cfg.Mode == "auto" ? Ui.Fg : Ui.Dim;
            lblManualCap.ForeColor = cfg.Mode == "manual" ? Ui.Fg : Ui.Dim;
            segProfile.Invalidate(); slider.Invalidate();
        }

        void UpdateManualLabel() { lblSlider.Text = slider.Value + "%"; }

        // ---------------- cabeçalho próprio (sem barra do Windows) ----------------
        static Bitmap logoCache;
        internal static Bitmap Logo()
        {
            if (logoCache == null)
            {
                try
                {
                    var s = typeof(MainForm).Assembly.GetManifestResourceStream("G15Fan.logo.png");
                    if (s != null)
                    {
                        using (var raw = new Bitmap(s))
                        {
                            // recorta os cantos pretos do logo com cantos arredondados
                            int w = raw.Width, h = raw.Height;
                            float inset = w * 0.035f;
                            var bmp = new Bitmap(w, h);
                            using (var g = Graphics.FromImage(bmp))
                            using (var path = Ui.Round(new RectangleF(inset, inset, w - 2 * inset, h - 2 * inset), w * 0.2f))
                            {
                                g.SmoothingMode = SmoothingMode.AntiAlias;
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                using (var tb = new TextureBrush(raw)) g.FillPath(tb, path);
                            }
                            logoCache = bmp;
                        }
                    }
                }
                catch { }
            }
            return logoCache;
        }

        static Icon AppIcon()
        {
            try
            {
                var s = typeof(MainForm).Assembly.GetManifestResourceStream("G15Fan.logo.ico");
                if (s != null) return new Icon(s);
            }
            catch { }
            return SystemIcons.Shield;
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; cp.Style |= 0x20000; return cp; }
        }

        // ---------------- atalhos de teclado globais ----------------
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        const int WM_HOTKEY = 0x0312;
        const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
        const int HK_WIDGET = 1, HK_OVERLAY = 2, HK_PANEL = 3;

        void RegisterHotkeys()
        {
            if (PreviewMode) return;   // a prévia (imagens do manual) não deve disputar os atalhos com o app aberto
            var falhou = new List<string>();
            if (!RegisterHotKey(Handle, HK_WIDGET, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.W)) falhou.Add("Ctrl+Alt+W");
            if (!RegisterHotKey(Handle, HK_OVERLAY, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.O)) falhou.Add("Ctrl+Alt+O");
            if (!RegisterHotKey(Handle, HK_PANEL, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.P)) falhou.Add("Ctrl+Alt+P");
            if (falhou.Count > 0 && lblStatus != null)
                lblStatus.Text = "Atalho ocupado: " + string.Join(", ", falhou.ToArray());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HK_WIDGET) ApplyWidget(widget.Visible && !widget.IsOverlay ? "off" : "float", true);
                else if (id == HK_OVERLAY) ApplyWidget(widget.Visible && widget.IsOverlay ? "off" : "overlay", true);
                else if (id == HK_PANEL) BringToFrontFromOutside();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterHotKey(Handle, HK_WIDGET); UnregisterHotKey(Handle, HK_OVERLAY); UnregisterHotKey(Handle, HK_PANEL);
            base.OnHandleDestroyed(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
            RegisterHotkeys();
        }

        void Drag(Control c)
        {
            c.MouseDown += delegate (object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
            };
        }

        Label HeaderButton(string text, int x, Color hover, EventHandler click)
        {
            var b = new Label
            {
                Text = text, Left = x, Top = 0, Width = 40, Height = 32,
                TextAlign = ContentAlignment.MiddleCenter, ForeColor = Ui.Dim, BackColor = Ui.Header,
                Font = new Font("Segoe UI", 9f), Cursor = Cursors.Hand
            };
            b.MouseEnter += delegate { b.BackColor = hover; b.ForeColor = Color.White; };
            b.MouseLeave += delegate { b.BackColor = Ui.Header; b.ForeColor = Ui.Dim; };
            // volta à cor normal antes da ação: se a janela some no clique, o botão não fica "aceso" ao reabrir
            b.Click += delegate (object s, EventArgs e) { b.BackColor = Ui.Header; b.ForeColor = Ui.Dim; click(s, e); };
            return b;
        }

        void BuildHeader()
        {
            var header = new Panel { Left = 0, Top = 0, Width = ClientSize.Width, Height = HeaderH, BackColor = Ui.Header };
            Controls.Add(header);
            int x = 18;
            var logo = Logo();
            if (logo != null)
            {
                var pb = new PictureBox { Image = logo, SizeMode = PictureBoxSizeMode.Zoom, Left = 20, Top = 14, Width = 30, Height = 30, BackColor = Ui.Header };
                header.Controls.Add(pb); Drag(pb);
                x = 60;
            }
            var t = new Label { Text = "Controle Térmico", Left = x - 2, Top = 11, Width = 320, Height = 24, ForeColor = Ui.Fg, BackColor = Ui.Header, Font = Ui.FAppTitle };
            var st = new Label { Text = "DELL G15 5520  •  MONITOR E VENTOINHAS", Left = x, Top = 35, Width = 320, Height = 16, ForeColor = Ui.Dim, BackColor = Ui.Header, Font = Ui.FSmall };
            header.Controls.Add(t); header.Controls.Add(st);
            Drag(header); Drag(t); Drag(st);
            infoBtn = HeaderButton("ⓘ", ClientSize.Width - 210, Ui.Hover, delegate { StartTutorial(); });
            infoBtn.Font = new Font("Segoe UI Symbol", 11f);
            new ToolTip().SetToolTip(infoBtn, "Como usar (tutorial)");
            header.Controls.Add(infoBtn);
            // Botão com texto (antes era um ícone ▣ que parecia o "maximizar" do Windows)
            var wb = HeaderButton("Widget", ClientSize.Width - 166, Ui.Hover, delegate { ApplyWidget(widget.Visible && !widget.IsOverlay ? "off" : "float", true); });
            widgetBtn = wb;
            wb.Width = 72; wb.Top = 6; wb.Height = 24;
            wb.Font = new Font("Segoe UI", 8.5f);
            new ToolTip().SetToolTip(wb, "Mostrar ou ocultar o widget flutuante (Ctrl+Alt+W)");
            header.Controls.Add(wb);
            header.Controls.Add(HeaderButton("—", ClientSize.Width - 88, Ui.Hover, delegate { WindowState = FormWindowState.Minimized; }));
            header.Controls.Add(HeaderButton("✕", ClientSize.Width - 46, Color.FromArgb(196, 43, 28), delegate { Close(); }));
       }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Ui.Line))
                e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        // ---------------- ciclo de controle (1 vez por segundo) ----------------
        void Tick()
        {
            DateTime now = DateTime.Now;
            int maxT = -1;

            foreach (var f in fans)
            {
                f.Temp = -1;
                foreach (int s in f.Sensors)
                {
                    int t = awcc != null ? awcc.SensorTemp(s) : 64 + s % 9;
                    if (t > 0 && t < 125 && t > f.Temp) f.Temp = t;
                }
                f.Rpm = awcc != null ? awcc.FanRpm(f.Id) : 3300 + f.Id;
                f.Pct = awcc != null ? awcc.FanPercent(f.Id) : 55;
                if (f.Temp > maxT) maxT = f.Temp;
            }
            int gpuN = nvidia.Temp;
            if (gpuN > 0 && gpuN < 125 && gpuN > maxT) maxT = gpuN;

            // Trava de segurança: sem leitura de temperatura -> devolve à BIOS
            if (maxT < 0)
            {
                readFailures++;
                if (readFailures >= 3 && !fallback)
                {
                    if (awcc != null) awcc.SetBalanced();
                    fallback = true;
                    appliedMode = 0xFFFF;
                }
            }
            else
            {
                readFailures = 0;
                if (fallback) { fallback = false; ctrl.Reset(); appliedMode = 0xFFFF; foreach (var f in fans) f.AppliedBoost = -1; }
            }

            int boost = -1;
            string line1 = "", line2 = "";
            Color color = Ui.Good;
            if (fallback)
            {
                line2 = "Sem leitura de temperatura: controle devolvido à BIOS por segurança";
                color = Ui.Hot;
            }
            else if (cfg.Mode == "auto" && maxT >= 0)
            {
                EnsureMode(Awcc.MODE_CUSTOM, now);
                boost = ctrl.Update(maxT, now);
                ApplyBoost(boost, now);
                line2 = ctrl.Reason;
                color = ctrl.Emergency ? Ui.Hot : Ui.Good;
                line1 = string.Format("Controlando por {0}°C  •  tendência {1:+0.0;-0.0;0.0}°C/s  •  previsão {2:0}°C  •  reforço {3}%",
                    maxT, ctrl.Slope, ctrl.Predicted, boost);
            }
            else if (cfg.Mode == "manual" && maxT >= 0)
            {
                EnsureMode(Awcc.MODE_CUSTOM, now);
                boost = slider.Value;
                bool emerg = maxT >= SmartController.EmergencyOn || (warnedEmergency && maxT > SmartController.EmergencyOff);
                warnedEmergency = emerg;
                if (emerg) boost = 100;
                ApplyBoost(boost, now);
                line2 = emerg ? "Segurança: temperatura alta, ventoinhas no máximo mesmo no manual" : "Modo manual";
                color = emerg ? Ui.Hot : Ui.Blue;
                line1 = "Temperatura máxima " + maxT + "°C  •  reforço " + boost + "%";
            }
            else if (cfg.Mode == "balanced")
            {
                EnsureMode(0x97, now);
                line2 = "A BIOS da Dell está controlando as ventoinhas";
                color = Ui.Blue;
                line1 = maxT >= 0 ? "Temperatura máxima " + maxT + "°C" : "";
            }
            else if (cfg.Mode == "gmode")
            {
                EnsureMode(Awcc.MODE_GMODE, now);
                line2 = "G-Mode ativo: desempenho máximo";
                color = Ui.Accent;
                line1 = maxT >= 0 ? "Temperatura máxima " + maxT + "°C" : "";
            }
            // no Automático a linha já é longa e a temperatura da NVIDIA já entra no "controlando por"
            if (gpuN > 0 && cfg.Mode != "auto") line1 +=(line1.Length > 0 ? "  •  " : "") + "GPU (NVIDIA) " + gpuN + "°C";

            info.Line1 = line1; info.Line2 = line2; info.Line2Color = color; info.Invalidate();

            bool showBoost = cfg.Mode == "auto" || cfg.Mode == "manual";
            for (int i = 0; i < cards.Count; i++)
            {
                var f = fans[i];
                var c = cards[i];
                c.Temp = f.Temp; c.Rpm = f.Rpm; c.Pct = f.Pct;
                c.Boost = showBoost ? f.AppliedBoost : -1;
                c.Invalidate();
            }

            graph.Add(maxT, boost >= 0 ? boost : -1);
            UpdateTray(maxT);
            // no widget vai a versão curta (sem o detalhe entre parênteses), que cabe na largura dele
            int par = line2.IndexOf(" (");
            if (widget != null) widget.UpdateData(fans, cfg.Mode, par > 0 ? line2.Substring(0, par) : line2, color);
        }

        void EnsureMode(uint mode, DateTime now)
        {
            if (appliedMode == mode && (now - lastModeApply).TotalSeconds < 30) return;
            bool ok = awcc == null || (mode == 0x97 ? awcc.SetBalanced() : awcc.SetMode(mode));
            appliedMode = mode;
            lastModeApply = now;
            lblStatus.Text = ok ? "Modo aplicado às " + now.ToString("HH:mm:ss") : "A BIOS recusou a troca de modo (" + now.ToString("HH:mm:ss") + ")";
            if (mode == Awcc.MODE_CUSTOM) foreach (var f in fans) f.AppliedBoost = -1;
        }

        void ApplyBoost(int boost, DateTime now)
        {
            bool refresh = (now - lastBoostApply).TotalSeconds >= 30;
            foreach (var f in fans)
            {
                if (f.AppliedBoost == boost && !refresh) continue;
                if (awcc == null || awcc.SetFanBoost(f.Id, boost)) f.AppliedBoost = boost;
            }
            if (refresh) lastBoostApply = now;
        }

        void UpdateTray(int t)
        {
            try
            {
                using (var bmp = new Bitmap(16, 16))
                using (var g = Graphics.FromImage(bmp))
                using (var font = new Font("Arial", t >= 100 ? 7f : 9f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(Ui.TempColor(t)))
                {
                    g.Clear(Ui.Header);
                    g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                    string s = t >= 0 ? t.ToString() : "--";
                    var size = g.MeasureString(s, font);
                    g.DrawString(s, font, brush, (16 - size.Width) / 2 + 1, (16 - size.Height) / 2 + 1);
                    IntPtr h = bmp.GetHicon();
                    var icon = (Icon)Icon.FromHandle(h).Clone();
                    DestroyIcon(h);
                    tray.Icon = icon;
                    if (trayIconCurrent != null) trayIconCurrent.Dispose();
                    trayIconCurrent = icon;
                }
                string mode = cfg.Mode == "auto" ? "Automático" : cfg.Mode == "manual" ? "Manual" : cfg.Mode == "gmode" ? "G-Mode" : "BIOS Dell";
                string tip = "G15: " + (t >= 0 ? t + "°C" : "--") + " • " + mode;
                tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
            catch { }
        }

        // ---------------- iniciar com o Windows (tarefa agendada, como administrador) ----------------
        static int RunSchtasks(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = Process.Start(psi)) { p.StandardOutput.ReadToEnd(); p.WaitForExit(10000); return p.ExitCode; }
            }
            catch { return -1; }
        }

        static bool StartupTaskExists() { return RunSchtasks("/query /tn \"G15Fan\"") == 0; }

        void SetStartupTask(bool on)
        {
            int rc = on
                ? RunSchtasks("/create /tn \"G15Fan\" /tr \"\\\"" + Application.ExecutablePath + "\\\" --tray\" /sc onlogon /rl highest /f")
                : RunSchtasks("/delete /tn \"G15Fan\" /f");
            lblStatus.Text = rc == 0
                ? (on ? "Vai iniciar junto com o Windows." : "Não vai mais iniciar com o Windows.")
                : "Não foi possível alterar a inicialização automática (código " + rc + ").";
        }

        // ---------------- encerramento seguro ----------------
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide(); ShowInTaskbar = false;
                tray.ShowBalloonTip(2500, "Controle Térmico G15", "Continua rodando perto do relógio. Para sair, clique com o botão direito no ícone.", ToolTipIcon.Info);
                return;
            }
            timer.Stop();
            if (awcc != null) awcc.SetBalanced(); // devolve o controle à BIOS
            tray.Visible = false;
            base.OnFormClosing(e);
        }
    }

    // ------------------------------------------------------------------
    // Modo Widget: janela compacta sempre no topo (flutuante ou overlay).
    // Só MOSTRA dados e repassa comandos à janela principal: nunca fala com a BIOS.
    // ------------------------------------------------------------------
    class WidgetForm : Form
    {
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        const int W = 244, HCompact = 120, HExpanded = 196;
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;

        readonly Config cfg;
        readonly Action<int> selectMode;
        readonly Action openPanel;
        bool overlay, expanded, posDirty;

        string[] names = new string[0];
        int[] temps = new int[0], rpms = new int[0];
        string mode = "auto", reason = "";
        Color reasonColor = Ui.Good;

        readonly Rectangle[] buttons = new Rectangle[3];
        readonly string[] buttonText = { "Auto", "G-Mode", "Painel" };
        int hover = -1;

        public WidgetForm(Config cfg, Action<int> selectMode, Action openPanel)
        {
            this.cfg = cfg;
            this.selectMode = selectMode;
            this.openPanel = openPanel;
            expanded = cfg.WidgetExpanded;

            Text = "Controle Térmico G15 — Widget";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Ui.Bg;
            DoubleBuffered = true;
            Size = new Size(W, expanded ? HExpanded : HCompact);
            Opacity = cfg.WidgetOpacity / 100.0;

            var wa = Screen.PrimaryScreen.WorkingArea;
            if (cfg.WidgetX >= 0 && cfg.WidgetY >= 0 && IsOnScreen(new Point(cfg.WidgetX + 20, cfg.WidgetY + 20)))
                Location = new Point(cfg.WidgetX, cfg.WidgetY);
            else
                Location = new Point(wa.Right - W - 16, wa.Top + 16);
            LocationChanged += delegate { cfg.WidgetX = Left; cfg.WidgetY = Top; posDirty = true; };

            var menu = new ContextMenuStrip();
            menu.Items.Add("Expandir / compactar", null, delegate { SetExpanded(!expanded); });
            var op = new ToolStripMenuItem("Transparência");
            foreach (int v in new[] { 100, 90, 80, 70 })
            {
                int val = v;
                op.DropDownItems.Add(val + "%", null, delegate { cfg.WidgetOpacity = val; cfg.Save(); Opacity = val / 100.0; });
            }
            menu.Items.Add(op);
            menu.Items.Add("Abrir painel", null, delegate { openPanel(); });
            menu.Items.Add("Fechar widget", null, delegate { cfg.Widget = "off"; cfg.Save(); Hide(); });
            ContextMenuStrip = menu;
        }

        static bool IsOnScreen(Point p)
        {
            foreach (var s in Screen.AllScreens) if (s.WorkingArea.Contains(p)) return true;
            return false;
        }

        // Não rouba o foco do jogo ou do programa aberto
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;        // WS_EX_TOOLWINDOW: fora do Alt+Tab
                cp.ExStyle |= 0x08000000;  // WS_EX_NOACTIVATE
                cp.ClassStyle |= 0x20000;  // sombra
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
            ApplyOverlayStyle();
        }

        public bool IsOverlay { get { return overlay; } }

        // Overlay: o mouse "atravessa" o widget (não atrapalha o jogo) e fica mais transparente
        public void SetOverlay(bool on)
        {
            overlay = on;
            if (on && expanded) SetExpanded(false);
            Opacity = on ? Math.Min(cfg.WidgetOpacity, 80) / 100.0 : cfg.WidgetOpacity / 100.0;
            if (IsHandleCreated) ApplyOverlayStyle();
            Invalidate();
        }

        void ApplyOverlayStyle()
        {
            int ex = GetWindowLong(Handle, GWL_EXSTYLE) | WS_EX_LAYERED;
            ex = overlay ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
            SetWindowLong(Handle, GWL_EXSTYLE, ex);
        }

        void SetExpanded(bool on)
        {
            if (overlay) on = false;
            expanded = on;
            cfg.WidgetExpanded = on; cfg.Save();
            Height = on ? HExpanded : HCompact;
            Invalidate();
        }

        // Recebe os dados do ciclo de controle da janela principal (1 vez por segundo)
        public void UpdateData(List<FanInfo> fans, string currentMode, string currentReason, Color color)
        {
            int n = Math.Min(2, fans.Count);
            names = new string[n]; temps = new int[n]; rpms = new int[n];
            for (int i = 0; i < n; i++) { names[i] = fans[i].Name; temps[i] = fans[i].Temp; rpms[i] = fans[i].Rpm; }
            mode = currentMode; reason = currentReason ?? ""; reasonColor = color;
            if (Visible)
            {
                Invalidate();
                SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // reforça "sempre no topo"
            }
            if (posDirty && (Control.MouseButtons & MouseButtons.Left) == 0) { posDirty = false; cfg.Save(); }
        }

        static string ModeLabel(string m)
        {
            return m == "manual" ? "MANUAL" : m == "balanced" ? "BIOS" : m == "gmode" ? "G-MODE" : "AUTO";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Draw(e.Graphics, Width, Height, expanded);
        }

        public void RenderTo(string png, bool asExpanded)
        {
            int h = asExpanded ? HExpanded : HCompact;
            using (var bmp = new Bitmap(W, h))
            using (var g = Graphics.FromImage(bmp))
            {
                Draw(g, W, h, asExpanded);
                bmp.Save(png);
            }
        }

        void Draw(Graphics g, int w, int h, bool exp)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Ui.Bg);
            using (var pen = new Pen(Ui.Line)) g.DrawRectangle(pen, 0, 0, w - 1, h - 1);

            // topo: título + modo atual
            using (var b = new SolidBrush(overlay ? Ui.Blue : Ui.Accent)) g.FillEllipse(b, 14, 15, 7, 7);
            Txt(g, overlay ? "G15 THERMAL • OVERLAY" : "G15 THERMAL", Ui.FCaption, Ui.Dim, new RectangleF(26, 8, 150, 20), StringAlignment.Near);
            string ml = ModeLabel(mode);
            float pillW = Math.Max(62f, g.MeasureString(ml, Ui.FCaption).Width + 18);   // "MANUAL" não cabia
            var pill = new RectangleF(w - 14 - pillW, 8, pillW, 21);
            using (var p = Ui.Round(pill, 10.5f))
            {
                using (var b = new SolidBrush(Ui.AccentTint)) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(90, Ui.Accent))) g.DrawPath(pen, p);
            }
            Txt(g, ml, Ui.FCaption, Ui.AccentSoft, pill, StringAlignment.Center);

            // linhas CPU / GPU
            for (int i = 0; i < names.Length; i++)
            {
                float y = 38 + i * 38;
                int t = temps[i];
                Txt(g, names[i], Ui.FTitle, Ui.Dim, new RectangleF(14, y, 40, 22), StringAlignment.Near);
                Txt(g, t > 0 ? t + "°" : "--", Ui.FValue, Ui.TempColor(t), new RectangleF(54, y - 2, 70, 26), StringAlignment.Near);
                Txt(g, rpms[i] >= 0 ? rpms[i].ToString("N0") + " RPM" : "-- RPM", Ui.FSmall, Ui.Fg, new RectangleF(w - 124, y, 110, 22), StringAlignment.Far);
                var bar = new RectangleF(14, y + 25, w - 28, 4);
                Ui.FillRound(g, Ui.Card2, bar, 2);
                if (t > 0)
                {
                    float frac = Math.Max(0.03f, Math.Min(1f, (t - 30) / 70f));
                    Ui.FillRound(g, Ui.TempColor(t), new RectangleF(bar.X, bar.Y, bar.Width * frac, bar.Height), 2);
                }
            }
            if (names.Length == 0) Txt(g, "Sem dados das ventoinhas", Ui.FSmall, Ui.Dim, new RectangleF(14, 50, w - 28, 20), StringAlignment.Near);

            if (!exp) return;

            // status + botões rápidos
            using (var b = new SolidBrush(reasonColor)) g.FillEllipse(b, 14, 124, 7, 7);
            Txt(g, reason, Ui.FSmall, Ui.Fg, new RectangleF(26, 117, w - 40, 20), StringAlignment.Near);
            float bw = (w - 28 - 12) / 3f;
            for (int i = 0; i < 3; i++)
            {
                buttons[i] = new Rectangle((int)(14 + i * (bw + 6)), 148, (int)bw, 32);
                bool active = (i == 0 && mode == "auto") || (i == 1 && mode == "gmode");
                using (var p = Ui.Round(buttons[i], 10))
                {
                    using (var b = new SolidBrush(active ? Ui.AccentTint : hover == i ? Ui.Hover : Ui.Card2)) g.FillPath(b, p);
                    if (active) using (var pen = new Pen(Color.FromArgb(90, Ui.Accent))) g.DrawPath(pen, p);
                }
                Txt(g, buttonText[i], active ? Ui.FBodyBold : Ui.FBody, active ? Ui.AccentSoft : Ui.Fg, buttons[i], StringAlignment.Center);
            }
        }

        static void Txt(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h)
        {
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = h, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(s, f, b, r, sf);
        }

        int ButtonAt(Point p)
        {
            if (!expanded) return -1;
            for (int i = 0; i < buttons.Length; i++) if (buttons[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = ButtonAt(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover != -1) { hover = -1; Invalidate(); } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int b = ButtonAt(e.Location);
            if (b == 0) { selectMode(0); return; }
            if (b == 1) { selectMode(3); return; }
            if (b == 2) { openPanel(); return; }
            if (e.Clicks == 2) { SetExpanded(!expanded); return; }
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // arrastar
        }
    }

    static class Program
    {
        static Awcc awccGlobal;

        static void RestoreBios()
        {
            try { if (awccGlobal != null) awccGlobal.SetBalanced(); } catch { }
        }

        // Pré-visualização sem administrador: dados simulados, salva um PNG da janela e sai.
        static void Preview(string png)
        {
            Application.EnableVisualStyles();
            var fans = new List<FanInfo> { new FanInfo { Id = 0x32 }, new FanInfo { Id = 0x33 } };
            fans[0].Sensors.Add(1); fans[1].Sensors.Add(6);
            MainForm.PreviewMode = true;
            var f = new MainForm(null, fans, false);
            f.Show();
            for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(50); }
            using (var bmp = new Bitmap(f.Width, f.Height))
            {
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(png);
            }
            f.RenderWidgetPreview(Path.ChangeExtension(png, null));
            f.RenderTutorialPreview(Path.ChangeExtension(png, null));
            Environment.Exit(0);
        }

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--preview") { Preview(args[1]); return; }

            // --demo <pasta>: janela de verdade com dados simulados, sem tocar nas ventoinhas (para testes)
            bool demo = args.Length >= 2 && args[0] == "--demo";
            string ns = demo ? "G15FanDemo" : "G15Fan";
            if (demo) Config.DirOverride = args[1];

            // --sair: pede à instância aberta para encerrar do jeito certo (devolvendo o controle à BIOS).
            // Usado pelo instalador antes de atualizar ou desinstalar.
            if (Array.IndexOf(args, "--sair") >= 0)
            {
                try
                {
                    EventWaitHandle ev;
                    if (EventWaitHandle.TryOpenExisting(ns + "_Exit", out ev))
                    {
                        ev.Set(); ev.Dispose();
                        // espera até 5 s a outra instância terminar
                        for (int i = 0; i < 50 && Process.GetProcessesByName("G15Fan").Length > 1; i++) Thread.Sleep(100);
                    }
                }
                catch { }
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, ns + "_SingleInstance", out created))
            {
                if (!created)
                {
                    // Já está rodando (talvez escondido perto do relógio): pede para a janela aberta aparecer.
                    try
                    {
                        EventWaitHandle ev;
                        if (EventWaitHandle.TryOpenExisting(ns + "_Show", out ev)) { ev.Set(); ev.Dispose(); return; }
                    }
                    catch { }
                    MessageBox.Show("O Controle Térmico G15 já está aberto (veja o ícone perto do relógio).", "Controle Térmico G15");
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e)
                {
                    RestoreBios();
                    MessageBox.Show("Erro inesperado; o controle foi devolvido à BIOS.\n\n" + e.Exception.Message, "Controle Térmico G15");
                };
                AppDomain.CurrentDomain.UnhandledException += delegate { RestoreBios(); };
                Microsoft.Win32.SystemEvents.SessionEnding += delegate { RestoreBios(); };

                List<FanInfo> fans;
                try
                {
                    if (demo)
                    {
                        fans = new List<FanInfo> { new FanInfo { Id = 0x32 }, new FanInfo { Id = 0x33 } };
                        fans[0].Sensors.Add(1); fans[1].Sensors.Add(6);
                    }
                    else
                    {
                        awccGlobal = new Awcc();
                        fans = awccGlobal.DiscoverFans();
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Não foi possível acessar o controle térmico da Dell.\n\n" + ex.Message +
                                    "\n\nVerifique se o programa foi aberto como administrador.", "Controle Térmico G15",
                                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                bool tray = Array.IndexOf(args, "--tray") >= 0;
                var form = new MainForm(awccGlobal, fans, tray);
                var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ns + "_Show");
                var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ns + "_Exit");
                var waiter = new Thread(delegate ()
                {
                    var handles = new WaitHandle[] { showEvent, exitEvent };
                    while (true)
                    {
                        int which = WaitHandle.WaitAny(handles);
                        try
                        {
                            if (which == 0) form.BeginInvoke((MethodInvoker)delegate { form.BringToFrontFromOutside(); });
                            else form.BeginInvoke((MethodInvoker)delegate { form.ExitFromOutside(); });
                        }
                        catch { }
                    }
                }) { IsBackground = true };
                waiter.Start();
                Application.Run(form);
                RestoreBios();
            }
        }
    }
}
