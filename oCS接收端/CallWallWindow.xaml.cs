using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Documents;
// 本项目同时引用了 WPF 与 WinForms（托盘图标），Color/Button 等类型有歧义，用别名消歧
using WButton = System.Windows.Controls.Button;
using WColor = System.Windows.Media.Color;

namespace OCSReceiver;

/// <summary>
/// 呼叫墙窗口：单个置顶窗口内堆叠显示多条呼叫卡片（与网页接收端"呼叫墙"同款样式，一个窗口足矣）。
/// 显示规则：
///   time &gt; 0（强制显示）：time 秒内不可关闭（✕ 禁用 / Esc 拦截 / Alt+F4 拦截）；
///                          时间到后卡片【保留】并转为可手动关闭（不自动消失）。
///   time &lt;= 0（仅展示，含历史 -1）：随时可手动关闭，不自动关闭。
/// 所有卡片都被手动关闭后窗口自动关闭；新呼叫到达时由 App 重新创建。
/// </summary>
public partial class CallWallWindow : Window
{
    private sealed class Card
    {
        public Border Container { get; set; } = null!;
        public TextBlock? MessText { get; set; }
        public TextBlock? CountdownText { get; set; }
        public TextBlock? HintText { get; set; }
        public WButton? CloseBtn { get; set; }
        public int Duration { get; set; }              // >0 强制显示；<=0 仅展示
        public bool Expired { get; set; }              // 强制显示的卡片：倒计时已结束（转为可关闭）
        public DateTime Start { get; } = DateTime.Now;
    }

    private readonly List<Card> _cards = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _obfTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };

    public CallWallWindow()
    {
        InitializeComponent();
        MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 60);
        _timer.Tick += (_, _) => Tick();
        _obfTimer.Tick += (_, _) => { if (!RandomizeObfRuns()) _obfTimer.Stop(); };
        // 有"强制显示期内"的卡片时，拦截一切关闭途径（Alt+F4 等系统级关闭同样拦截）；
        // 强制期已过或全部为"仅展示"卡片时才允许关闭
        Closing += (_, e) =>
        {
            if (HasActiveForced())
            {
                e.Cancel = true;
                UpdateCloseButton();
            }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !HasActiveForced()) Close();
        };
        Loaded += (_, _) => { Activate(); Topmost = true; };
    }

    /// <summary>是否存在"强制显示期内"（倒计时未结束）的卡片。</summary>
    private bool HasActiveForced() => _cards.Any(c => c.Duration > 0 && !c.Expired);

    /// <summary>✕ 按钮可用性：有强制显示期内的卡片时禁用。</summary>
    private void UpdateCloseButton()
    {
        bool blocked = HasActiveForced();
        CloseWallBtn.IsEnabled = !blocked;
        CloseWallBtn.ToolTip = blocked
            ? "有强制显示期内的呼叫，暂不可关闭（时间到后自动变为可关闭）"
            : "关闭本窗口（已展示的呼叫不会重复弹出）";
    }

    /* ---------- Minecraft § 格式渲染（v1.4） ----------
     * §0-§9/a-f 颜色 · §l 粗 §o 斜 §n 下划 §m 删除 §k 乱码 §r 重置。
     * 数据里存原文（含 § 码）：老版本接收端原样显示，互不影响；新端渲染后展示。 */
    private static readonly System.Collections.Generic.Dictionary<char, WColor> McColors =
        new System.Collections.Generic.Dictionary<char, WColor>
    {
        ['0'] = WColor.FromRgb(0x00, 0x00, 0x00), ['1'] = WColor.FromRgb(0x00, 0x00, 0xAA),
        ['2'] = WColor.FromRgb(0x00, 0xAA, 0x00), ['3'] = WColor.FromRgb(0x00, 0xAA, 0xAA),
        ['4'] = WColor.FromRgb(0xAA, 0x00, 0x00), ['5'] = WColor.FromRgb(0xAA, 0x00, 0xAA),
        ['6'] = WColor.FromRgb(0xFF, 0xAA, 0x00), ['7'] = WColor.FromRgb(0xAA, 0xAA, 0xAA),
        ['8'] = WColor.FromRgb(0x55, 0x55, 0x55), ['9'] = WColor.FromRgb(0x55, 0x55, 0xFF),
        ['a'] = WColor.FromRgb(0x55, 0xFF, 0x55), ['b'] = WColor.FromRgb(0x55, 0xFF, 0xFF),
        ['c'] = WColor.FromRgb(0xFF, 0x55, 0x55), ['d'] = WColor.FromRgb(0xFF, 0x55, 0xFF),
        ['e'] = WColor.FromRgb(0xFF, 0xFF, 0x55), ['f'] = WColor.FromRgb(0xFF, 0xFF, 0xFF),
    };
    private const string ObfPool = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789#$%&@?!§±×÷";
    private static readonly Random McRand = new();
    
    private sealed class McSeg
    {
        public string Text = "";
        public WColor? Color;
        public bool Bold, Italic, Underline, Strike, Obf;
    }
    
    private static System.Collections.Generic.List<McSeg> ParseMcText(string raw, WColor defaultColor)
    {
        var segs = new System.Collections.Generic.List<McSeg>();
        var cur = new McSeg();
        var buf = new System.Text.StringBuilder();
        void Flush()
        {
            if (buf.Length == 0) return;
            cur.Text = buf.ToString();
            segs.Add(cur);
            cur = new McSeg { Color = cur.Color, Bold = cur.Bold, Italic = cur.Italic,
                              Underline = cur.Underline, Strike = cur.Strike, Obf = cur.Obf };
            buf.Clear();
        }
        for (int i = 0; i < raw.Length; i++)
        {
            char ch = raw[i];
            if (ch == '§' && i + 1 < raw.Length)
            {
                Flush();
                char code = char.ToLower(raw[++i]);
                if (McColors.ContainsKey(code)) cur.Color = McColors[code];
                else if (code == 'l') cur.Bold = true;
                else if (code == 'o') cur.Italic = true;
                else if (code == 'n') cur.Underline = true;
                else if (code == 'm') cur.Strike = true;
                else if (code == 'k') cur.Obf = true;
                else if (code == 'r') { cur.Color = defaultColor; cur.Bold = cur.Italic = cur.Underline = cur.Strike = cur.Obf = false; }
            }
            else buf.Append(ch);
        }
        Flush();
        return segs;
    }
    
    private static TextBlock BuildMcTextBlock(string raw, WColor defaultColor, double fontSize)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(defaultColor)
        };
        if (raw.IndexOf('§') < 0) { tb.Inlines.Add(new Run(raw)); return tb; }
        foreach (var seg in ParseMcText(raw, defaultColor))
        {
            var run = new Run(seg.Text)
            {
                Foreground = new SolidColorBrush(seg.Color ?? defaultColor),
                FontWeight = seg.Bold ? FontWeights.Bold : FontWeights.Normal,
                FontStyle = seg.Italic ? FontStyles.Italic : FontStyles.Normal
            };
            if (seg.Underline || seg.Strike)
            {
                var deco = new TextDecorationCollection();
                if (seg.Underline) deco.Add(new TextDecoration { Location = TextDecorationLocation.Underline });
                if (seg.Strike) deco.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
                run.TextDecorations = deco;
            }
            if (seg.Obf) run.Tag = "mc-obf"; // 乱码 Run：_obfTimer 定期随机化
            tb.Inlines.Add(run);
        }
        return tb;
    }
    
    /// <summary>乱码 tick：随机化所有 mc-obf Run（MC §k 效果）。返回是否还有乱码 Run。</summary>
    private bool RandomizeObfRuns()
    {
        bool any = false;
        foreach (var card in _cards)
        {
            if (card?.MessText == null) continue;
            foreach (var inline in card.MessText.Inlines)
            {
                if (inline is Run r && "mc-obf".Equals(r.Tag as string))
                {
                    any = true;
                    var buf = new System.Text.StringBuilder(r.Text.Length);
                    for (int i = 0; i < r.Text.Length; i++)
                        buf.Append(ObfPool[McRand.Next(ObfPool.Length)]);
                    r.Text = buf.ToString();
                }
            }
        }
        return any;
    }
    
        /// <summary>加入一条呼叫卡片。</summary>
    public void AddCall(NoticeEntry entry)
    {
        bool forced = entry.Time > 0;

        var panel = new StackPanel();
        var messText = BuildMcTextBlock(entry.Mess, WColor.FromRgb(0x7C, 0x2D, 0x12), 30);
        panel.Children.Add(messText);

        var card = new Card { Duration = forced ? entry.Time : 0, MessText = messText };
        if (entry.Mess.IndexOf("§k", StringComparison.Ordinal) >= 0) _obfTimer.Start();

        if (forced)
        {
            card.CountdownText = new TextBlock
            {
                FontSize = 14,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0),
                Foreground = new SolidColorBrush(WColor.FromRgb(0xB4, 0x53, 0x09))
            };
            panel.Children.Add(card.CountdownText);

            card.HintText = new TextBlock
            {
                Text = "强制显示中 · 此期间不可手动关闭",
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = new SolidColorBrush(WColor.FromRgb(0xB4, 0x53, 0x09)),
                Opacity = 0.8
            };
            panel.Children.Add(card.HintText);

            // 关闭按钮：强制期内隐藏，时间到后显示
            card.CloseBtn = MakeCloseButton(card);
            card.CloseBtn.Visibility = Visibility.Collapsed;
            panel.Children.Add(card.CloseBtn);
        }
        else
        {
            // 仅展示：随时可手动关闭，不自动关闭
            card.CloseBtn = MakeCloseButton(card);
            panel.Children.Add(card.CloseBtn);
            card.HintText = new TextBlock
            {
                Text = "仅展示 · 可手动关闭，不自动关闭",
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                Foreground = new SolidColorBrush(WColor.FromRgb(0xB4, 0x53, 0x09)),
                Opacity = 0.8
            };
            panel.Children.Add(card.HintText);
        }

        card.Container = new Border
        {
            BorderBrush = new SolidColorBrush(WColor.FromRgb(0xEA, 0x58, 0x0C)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(WColor.FromRgb(0xFF, 0xFB, 0xEB)),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 10),
            Child = panel
        };

        _cards.Add(card);
        WallPanel.Children.Add(card.Container);
        UpdateCloseButton();
        if (!_timer.IsEnabled) _timer.Start();
        Tick();
    }

    private WButton MakeCloseButton(Card card)
    {
        var btn = new WButton
        {
            Content = "✕ 关闭",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Padding = new Thickness(16, 4, 16, 4),
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        btn.Click += (_, _) => RemoveCard(card);
        return btn;
    }

    private void RemoveCard(Card card)
    {
        _cards.Remove(card);
        WallPanel.Children.Remove(card.Container);
        UpdateCloseButton();
        if (_cards.Count == 0) { Close(); return; }
        if (!HasActiveForced()) _timer.Stop();
    }

    private void Tick()
    {
        bool anyActive = false;
        for (int i = _cards.Count - 1; i >= 0; i--)
        {
            var c = _cards[i];
            if (c.Duration <= 0) continue;   // 仅展示的卡片不倒计时
            if (c.Expired) continue;         // 强制期已过的卡片：保留，等手动关闭
            anyActive = true;

            int remain = c.Duration - (int)(DateTime.Now - c.Start).TotalSeconds;
            if (remain <= 0)
            {
                // 时间到：卡片保留，转为可手动关闭（不自动消失）
                c.Expired = true;
                c.CountdownText!.Text = "⏰ 时间到 · 可关闭";
                c.HintText!.Text = "强制显示期已结束";
                c.CloseBtn!.Visibility = Visibility.Visible;
                continue;
            }
            c.CountdownText!.Text = $"剩余时间 {remain / 60:00}:{remain % 60:00}";
        }
        UpdateCloseButton();
        if (!anyActive) _timer.Stop();
    }

    private void CloseWallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (HasActiveForced()) { UpdateCloseButton(); return; } // 双保险
        Close();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { /* 忽略 */ }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _obfTimer.Stop();
        _timer.Stop();
        base.OnClosed(e);
    }
}