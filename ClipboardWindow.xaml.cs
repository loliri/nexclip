using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using NexClip.Desktop.Services;
using System.Windows.Automation;
using Windows.Foundation;
using Windows.Graphics;
// 只取 VirtualKey:直接 using Windows.System 会与 Microsoft.UI.Dispatching.DispatcherQueueTimer 撞名
using VirtualKey = Windows.System.VirtualKey;

namespace NexClip.Desktop;

/// <summary>
/// 剪贴板主窗口:轻量工具窗——无标题栏/无窗口按钮/不占任务栏(WS_EX_TOOLWINDOW)。
///
/// <para><b>默认"静默浮窗"</b>:呼出时窗口以 WS_EX_NOACTIVATE + SW_SHOWNOACTIVATE 出现,
/// 前台与键盘焦点始终留在目标应用身上。因此粘贴不需要隐藏窗口、不需要回焦,
/// Ctrl+V 直接落到用户正在编辑的输入框里 —— 那条"隐藏→等 Windows 恢复焦点→注入"的
/// 脆弱链路只在需要打字时才走。</para>
///
/// <para><b>代价</b>:不激活的窗口收不到任何键盘消息,所以拾取模式下的 Esc / 方向键 / 回车
/// 由 WH_KEYBOARD_LL 截获后转给页面(见 <see cref="OnKeyboardHook"/>);
/// 而"打字"这件事无法用钩子伪造(没有 WM_CHAR、没有 IME 组合、没有光标),
/// 所以点搜索框、按 Ctrl+F、打开改名弹窗时会转入输入模式(<see cref="BeginTextInput"/>)再正常输入。</para>
/// </summary>
public sealed partial class ClipboardWindow : Window
{
    /// <summary>
    /// 窗口最小宽度。配合把 SelectorBarItem 内边距压到 10,0,从 440 收到 400。
    /// 这个值不是随便定的:顶部 7 个分类标签(全部/文本/图片/文件/链接/收藏/即时互传)
    /// 文字总宽约 300px,加上必要内边距与左右页边距(16×2)后接近 400。
    /// 再往下压会开始裁切标签,需先改成横向滚动或精简标签。
    /// </summary>
    private const double MinWidthDips = 400;
    private const double MinHeightDips = 400;

    private DispatcherQueueTimer? _hideTimer;
    /// <summary>隐藏到托盘后的内存回收延迟定时器(避免快速切换时频繁回收)。</summary>
    private DispatcherQueueTimer? _trimTimer;
    // 点击窗口外部后会延迟隐藏;快捷键在这段时间内再次触发时应直接取消隐藏并呼出窗口,
    // 避免第一次快捷键只完成“待隐藏”状态切换,用户需要再按一次才能看到窗口。
    private bool _hidePending;

    /// <summary>显示保护期:热键/托盘呼出后短暂忽略"假 Deactivated",避免窗口刚显示就被自动隐藏吞掉。</summary>
    private DateTime _showGuardUntil = DateTime.MinValue;

    /// <summary>呼出前的前台窗口(粘贴目标);呼出时记录。</summary>
    private IntPtr _pasteTarget;

    /// <summary>呼出前窗口内的焦点控件(输入框);恢复焦点时精确回焦。</summary>
    private IntPtr _pasteFocus;

    /// <summary>呼出前由 UI Automation 看到的焦点元素;用于 Chromium/Electron 等自绘输入框。</summary>
    private AutomationElement? _pasteAutomationFocus;

    private readonly object _automationFocusSync = new();
    private AutomationElement? _lastExternalAutomationFocus;
    private IntPtr _lastExternalAutomationRoot;
    /// <summary>UIA 全局焦点事件是否已注册成功(1=已注册)。后台注册线程写,看门狗与诊断读。</summary>
    private int _uiaTrackingReady;

    private bool _isPasting;

    // ── 静默浮窗(不抢焦点)状态 ─────────────────────────────────────────
    /// <summary>
    /// 窗口当前以 WS_EX_NOACTIVATE 显示,焦点从未离开目标应用。
    /// 这是默认呼出方式:目标窗口保持前台与输入焦点,注入的 Ctrl+V 直接落到它身上,
    /// 不需要隐藏窗口、不需要回焦,也就没有"贴错窗口 / 输入法候选框跳到左上角"那一类问题。
    /// </summary>
    private bool _silentShown;

    /// <summary>静默显示那一刻的前台窗口。用于区分"还是原来那个目标"和"用户已经换到别处"。</summary>
    private IntPtr _silentForeground;

    /// <summary>正在隐藏(防止 Hide 触发的可见性回调再次进入隐藏流程)。</summary>
    private bool _hiding;

    /// <summary>
    /// 正在做模式切换(拾取 ↔ 输入)。切换过程中系统会补发一次 Deactivated,
    /// 那不是"用户点了别处",不能据此关闭窗口。
    /// </summary>
    private bool _switchingMode;

    // ── 显示 / 隐藏的淡入淡出 ───────────────────────────────────────────
    /// <summary>淡入、淡出各自的时长(毫秒)。</summary>
    private const int WindowFadeInMs = 160;
    private const int WindowFadeOutMs = 120;
    private DispatcherQueueTimer? _fadeTimer;
    private long _fadeStartTicks;
    private int _fadeDurationMs;
    private byte _fadeFrom;
    private byte _fadeTo;
    private Action? _fadeCompleted;
    /// <summary>当前整窗不透明度(0~255)。淡入淡出都从它出发,中途反向也能平滑接上。</summary>
    private byte _windowAlpha = 255;
    /// <summary>淡出进行中:淡完才真正隐藏;期间再次呼出会取消隐藏并反向淡入。</summary>
    private bool _fadeOutPending;

    private IntPtr _keyboardHook;
    private NativeMethods.LowLevelKeyboardProc? _keyboardHookProc;

    /// <summary>
    /// 拾取模式下"按下时被吞掉"的键。抬起时只有这些键才需要一并吞掉,
    /// 否则会把用户在目标应用里正常按键的抬起也吃掉(比如按住 Shift 的尾巴)。
    /// 钩子回调与 UI 都在同一线程,不需要加锁。
    /// </summary>
    private readonly HashSet<uint> _swallowedKeys = new();

    private IntPtr _mouseHook;
    private NativeMethods.LowLevelMouseProc? _mouseHookProc;
    private IntPtr _foregroundHook;
    private NativeMethods.WinEventDelegate? _foregroundHookProc;

    /// <summary>子类化窗口过程读取:静默期间点击不激活窗口(WM_MOUSEACTIVATE → MA_NOACTIVATE)。</summary>
    private static volatile bool _suppressMouseActivate = true;

    /// <summary>
    /// 当前窗口实例。子类化过程是静态委托(不能捕获实例),点搜索框那条路要回到实例上切模式。
    /// 本应用只有一个剪贴板窗口,不需要按 hwnd 做映射。
    /// </summary>
    private static ClipboardWindow? _current;

    /// <summary>屏幕坐标是否落在搜索框上。由页面注入 —— 子类化过程是静态的,拿不到 XAML 树。</summary>
    private static Func<IntPtr, int, int, bool>? _searchBoxHitTest;

    /// <summary>粘贴时回焦的硬超时:回焦只是"锦上添花",绝不允许它拖住粘贴。</summary>
    private const int FocusRestoreTimeoutMs = 800;

    /// <summary>
    /// 注入粘贴键前等待用户松开修饰键的上限。
    /// 300ms 是权衡:太短则热键(Alt+V)的按键还按着,叠加成 Ctrl+Alt+V;
    /// 太长则用户感到迟滞。超时后仍继续粘贴,不牺牲成功率。
    /// </summary>
    private const int ModifierReleaseTimeoutMs = 300;

    /// <summary>窗口显示完成事件(页面订阅:聚焦列表支持键盘操作)。</summary>
    public event Action? Shown;

    public ClipboardWindow()
    {
        InitializeComponent();
        Title = "NexClip 剪贴板";
        SystemBackdrop = App.CreateBackdrop();
        DisableCaptionDoubleClick();
        _current = this;
        // if (Content is Views.ClipboardMainPage hitTestPage)
        // {
        //     _searchBoxHitTest = hitTestPage.IsScreenPointInSearchBox;
        // }

        // 静默浮窗的样式必须在构造期就位:窗口从不激活,Activated 事件不会触发,
        // 靠"激活时补样式"就永远补不上 —— 任务栏与 Alt-Tab 里会留下一个影子窗口。
        ApplyToolWindowStyle();
        NativeMethods.SetNoActivate(WinRT.Interop.WindowNative.GetWindowHandle(this));

        // 轻量工具窗:去掉系统标题栏与窗口按钮
        ExtendsContentIntoTitleBar = true;
        if (AppWindow.TitleBar is { } titleBar)
        {
            titleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        }

        // 尺寸记忆:有记忆用记忆(下限=最小尺寸);首次显示默认宽度 = 最小宽度
        var winSize = App.Services.Settings;
        if (winSize.WindowWidth > 0 && winSize.WindowHeight > 0)
        {
            var w = Math.Max(winSize.WindowWidth, MinWidthDips);
            var h = Math.Max(winSize.WindowHeight, MinHeightDips);
            AppWindow.Resize(new SizeInt32(DipsToPx(w), DipsToPx(h)));
        }
        else
        {
            AppWindow.Resize(new SizeInt32(DipsToPx(MinWidthDips), DipsToPx(600)));
        }
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = DipsToPx(MinWidthDips);
            presenter.PreferredMinimumHeight = DipsToPx(MinHeightDips);
        }

        // 失焦(点击外部)→ 延迟隐藏;200ms 窗口内留给托盘/热键的"切换"语义。
        // 注意:窗口从隐藏恢复显示瞬间会因焦点竞争触发一次"假 Deactivated",
        // 若立即启动隐藏 timer,窗口刚显示就被吞掉(表现为"快捷键第二次失效")。
        // 显示保护期内忽略 Deactivated,保护期过后用户点击外部仍正常自动隐藏。
        Activated += (_, e) =>
        {
            ApplyToolWindowStyle();
            // 淡出途中窗口又被激活(用户点回来了):取消这次隐藏,反向淡入。
            // 少了这一句,窗口会在用户刚点回来的一瞬间自己消失。
            if (e.WindowActivationState != WindowActivationState.Deactivated && _fadeOutPending)
            {
                _fadeOutPending = false;
                _hideTimer?.Stop();
                _hidePending = false;
                StartWindowFade(255, WindowFadeInMs, null);
            }
            if (e.WindowActivationState == WindowActivationState.Deactivated && !App.IsExiting)
            {
                // 模式切换(拾取→输入)本身会让系统补发一次 Deactivated,那不代表用户离开
                if (_switchingMode) return;
                if (DateTime.UtcNow < _showGuardUntil) return;
                // 置顶时点击外部仅失去焦点,不自动隐藏;用户可继续浏览/操作条目。
                if (IsTopmost) return;
                // 粘贴进行中:本窗口的隐藏由 HideAndInjectPasteAsync 自己安排
                // (它要精确控制隐藏→目标回焦→注入→按需恢复的时序),
                // 这里再挂一个隐藏定时器会与那条流程打架。
                if (_isPasting) return;
                // 注意:此处不能就地判断"焦点是否被自家浮窗接走"。
                // WM_ACTIVATE(WA_INACTIVE) 处理期间 GetForegroundWindow() 未必已切到新前台,
                // 一旦误判就直接跳过启动定时器,而 Deactivated 不会再来第二次,
                // 窗口会永久停在"可见但失焦"。判定统一延后到 _hideTimer 的 Tick 内做。
                _hidePending = true;
                EnsureHideTimer();
                _hideTimer!.Start();
            }
        };

        // 关闭按钮 = 隐藏到托盘(退出流程除外);关闭/退出前记忆当前窗口尺寸
        AppWindow.Closing += (_, e) =>
        {
            RemoveSilentHooks();
            PersistWindowSize();
            if (!App.IsExiting && App.Services.Settings.CloseToTray)
            {
                e.Cancel = true;
                HideWindow(animate: true);
            }
        };

        // 窗口隐藏到托盘后延迟回收驻留内存:UI 不可见时无需保留缩略图解码缓存与 LOH 碎片。
        // 延迟 90 秒是为了避开"呼出-粘贴-隐藏"的高频节奏,只在用户真正离开后才回收,
        // 否则每次隐藏都清空工作集会把代价转嫁到下一次呼出的硬缺页上。
        _trimTimer = DispatcherQueue.CreateTimer();
        _trimTimer.Interval = TimeSpan.FromSeconds(90);
        _trimTimer.IsRepeating = false;
        _trimTimer.Tick += (_, _) =>
        {
            try
            {
                _trimTimer?.Stop();
                if (App.IsExiting || AppWindow.IsVisible) return;
                if (Content is Views.ClipboardMainPage page) page.SetPreviewsActive(false);
                App.Services.Main.SetPreviewActive(false);
                // 压缩式 GC 与 EmptyWorkingSet 都不需要 UI 线程,放到后台线程避免界面卡顿与消息泵重入
                _ = Task.Run(NativeMethods.TrimProcessWorkingSet);
            }
            catch
            {
                // 窗口已销毁等异常场景直接忽略,不影响功能
            }
        };

        AppWindow.Changed += (sender, e) =>
        {
            if (!e.DidVisibilityChange || App.IsExiting || _trimTimer is null) return;
            _trimTimer.Stop();
            App.Services.HistoryVm.SetViewVisible(sender.IsVisible);
            if (sender.IsVisible)
            {
                App.Services.Main.SetPreviewActive(true);
                if (Content is Views.ClipboardMainPage page) page.SetPreviewsActive(true);
            }
            else
            {
                _trimTimer.Start();
            }
        };

        App.Services.HistoryVm.SetViewVisible(AppWindow.IsVisible);
        // 静默启动时窗口从未显示，Hide 不一定产生可见性变化事件，也需要启动空闲回收计时。
        if (!AppWindow.IsVisible) _trimTimer.Start();

        if (Content is FrameworkElement root)
        {
            root.Loaded += (_, _) => SetupDragRegions();
        }

        // UIA 全局焦点事件的注册是一次跨进程调用:它会连接当前所有顶层窗口的 UIA 提供者,
        // 只要系统里存在任何一个不响应消息的窗口(explorer 的 XAML 岛、输入法辅助窗口、
        // 已卡住的第三方应用都算),这个调用就会无限期阻塞,且客户端侧没有任何超时/取消能打断它。
        // 它此前直接写在构造函数里,等于把 UI 线程连同其后的托盘、热键、剪贴板监听一起拖死
        // (表现为日志停在"亚克力不透明度已应用",之后既无 NotifyIcon 也无任何捕获记录)。
        // 因此改到后台线程注册:注册不上只损失"热键呼出前缓存焦点"这一优化,
        // 粘贴路径本身仍会实时解析焦点,功能不受影响。
        StartAutomationFocusTracking();
    }

    /// <summary>
    /// 在后台线程注册 UIA 全局焦点监听。
    ///
    /// 该注册必须离开 UI 线程:它是无超时的跨进程调用,踩到无响应窗口就会永久阻塞。
    /// 注册成功前 <see cref="TryGetTrackedAutomationFocus"/> 一律返回 false,
    /// 调用方会自动退回实时解析焦点,因此本方法只影响优化、不影响正确性。
    /// </summary>
    private void StartAutomationFocusTracking()
    {
        var thread = new Thread(() =>
        {
            try
            {
                Automation.AddAutomationFocusChangedEventHandler(TrackExternalAutomationFocus);
                Volatile.Write(ref _uiaTrackingReady, 1);
            }
            catch (Exception ex)
            {
                Log.Warn($"UIA 焦点监听注册失败,粘贴回焦退回实时解析: {ex.Message}");
                return;
            }
            TryTrackCurrentAutomationFocus();
        })
        {
            // 该线程可能永远卡在注册调用上,必须是后台线程,否则会拖住进程退出
            IsBackground = true,
            Name = "NexClip.UiaFocusTracking",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();

        // 注册线程自己无法报告"我正在被阻塞",只能由外部定时观察:
        // 这条日志是排查"启动后无响应"的关键线索,缺失它会让人误判为托盘/热键故障。
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            if (Volatile.Read(ref _uiaTrackingReady) == 0)
            {
                Log.Warn("UIA 焦点监听注册 20 秒未完成(系统内存在不响应消息的窗口),已放弃等待;粘贴回焦退回实时解析");
            }
        });
    }

    // ---- 窗口子类化:禁用标题栏双击最大化 + 静默期间点击不激活 ----
    // 静态持有委托避免被 GC 回收。
    private static IntPtr _origWndProc = IntPtr.Zero;
    private static readonly NativeMethods.WndProc NoDblClickWndProc = (hwnd, msg, wParam, lParam) =>
    {
        if (msg == NativeMethods.WmNcLButtonDblClk) return IntPtr.Zero;
        // 淡出期间吞掉鼠标消息:窗口已经决定要收起,这 100 多毫秒里落在它身上的点击
        // 不该再触发"选中条目/粘贴"这类动作(否则会贴到用户刚点过的地方)。
        // 鼠标在 WinUI 3 里以 WM_POINTER* 送达,传统的 WM_MOUSE* 也要一并拦住。
        if (_current is { _fadeOutPending: true } && msg is >= 0x0200 and <= 0x020E) return IntPtr.Zero;
        // 点击不激活:静默浮窗里选条目、滚列表、点按钮都不该把前台抢过来。
        // 返回 MA_NOACTIVATE 之后鼠标消息照常送达(悬停/点击/拖拽都正常),只是窗口不被激活。
        //
        // 唯一例外是搜索框:那是用户明确要打字。这里先清掉 WS_EX_NOACTIVATE,再返回 MA_ACTIVATE
        // 让系统走它自己的激活流程 —— 焦点、输入队列、输入法上下文都由系统重建,
        // 比事后再 AttachThreadInput 硬抢前台可靠得多(那条路在鼠标点击上下文里经常抢不到)。
        if (msg == NativeMethods.WmMouseActivate && _suppressMouseActivate)
        {
            if (_current is { _silentShown: true } &&
                NativeMethods.GetCursorPos(out var pt) &&
                _searchBoxHitTest?.Invoke(hwnd, pt.X, pt.Y) == true)
            {
                _current.EnterInputModeByClick(hwnd);
                return new IntPtr(NativeMethods.MaActivate);
            }
            return new IntPtr(NativeMethods.MaNoActivate);
        }
        return NativeMethods.CallWindowProc(_origWndProc, hwnd, msg, wParam, lParam);
    };

    private void DisableCaptionDoubleClick()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var procPtr = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(NoDblClickWndProc);
            var old = (IntPtr)NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlWndproc, procPtr.ToInt64());
            if (old != IntPtr.Zero) _origWndProc = old;
        }
        catch (Exception ex)
        {
            Log.Error("禁用标题栏双击最大化失败", ex);
        }
    }

    /// <summary>不占任务栏 / 不出现在 Alt-Tab(工具窗样式)。在激活时重申,避免被框架覆盖。</summary>
    private void ApplyToolWindowStyle()    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle);
        if ((ex & NativeMethods.WsExToolwindow) == 0 || (ex & NativeMethods.WsExAppwindow) != 0)
        {
            ex |= NativeMethods.WsExToolwindow;
            ex &= ~NativeMethods.WsExAppwindow;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, ex);
        }
    }

    private void EnsureHideTimer()
    {
        if (_hideTimer is not null) return;
        _hideTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(50);
        _hideTimer.Tick += (_, _) =>
        {
            _hidePending = false;
            _hideTimer?.Stop();
            if (App.IsExiting) return;
            // 置顶模式下永不自动隐藏 —— 与 Activated 事件里的守卫保持一致。
            // 缺了这句的后果:粘贴流程 Hide 再 Show 之后,若 Timer 仍在跑,
            // 会把刚恢复的窗口又隐藏一次,用户看到"双击粘贴后窗口还是关了"。
            if (IsTopmost) return;
            // 焦点被复制直达浮窗接走时取消隐藏:浮窗是复制的即时反馈,
            // 不应把用户正在浏览的剪贴板窗口顶掉。50ms 后前台句柄已稳定,此处判定可靠。
            if (IsFocusTakenByLinkToast()) return;
            PersistWindowSize();
            HideWindow(animate: true);
        };
    }

    // ── 显示 / 隐藏的淡入淡出 ───────────────────────────────────────────
    //
    // WinUI 没有窗口级透明度接口:只改 XAML 根元素的 Opacity,背景材质(Mica/亚克力)那一层
    // 仍然是不透明的,收起时会留下一块空材质面板再"啪"地消失。所以整窗淡入淡出只能走
    // WS_EX_LAYERED + SetLayeredWindowAttributes 的整体 alpha;淡入结束后立刻摘掉分层样式,
    // 稳态窗口与改动前完全一致。

    /// <summary>
    /// 隐藏窗口。<paramref name="animate"/> 为 true 时先淡出再隐藏;false 立即隐藏
    /// (粘贴流程用:那条路径依赖"窗口隐藏 → Windows 自然恢复目标前台"的时序,不能等动画)。
    /// </summary>
    private void HideWindow(bool animate)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (!animate || App.IsExiting || !NativeMethods.IsWindowVisible(hwnd))
        {
            CancelWindowFade();
            DoHideWindow(hwnd);
            return;
        }
        if (_fadeOutPending) return;   // 已经在淡出,别把进度重置一遍
        _fadeOutPending = true;
        StartWindowFade(0, WindowFadeOutMs, () =>
        {
            if (!_fadeOutPending) return;   // 期间被"再次呼出"取消了
            _fadeOutPending = false;
            DoHideWindow(hwnd);
            // 先隐藏再复位不透明度:反过来的话窗口会以全不透明闪一帧才消失
            _windowAlpha = 255;
            NativeMethods.SetWindowAlpha(hwnd, 255);
        });
    }

    private void DoHideWindow(IntPtr hwnd)
    {
        AppWindow.Hide();
        NativeMethods.ShowWindow(hwnd, 0 /* SW_HIDE */);
    }

    /// <summary>停止正在进行的淡入淡出,并把不透明度复位为完全不透明。</summary>
    private void CancelWindowFade()
    {
        _fadeTimer?.Stop();
        _fadeCompleted = null;
        _fadeOutPending = false;
        if (_windowAlpha == 255) return;
        _windowAlpha = 255;
        NativeMethods.SetWindowAlpha(WinRT.Interop.WindowNative.GetWindowHandle(this), 255);
    }

    /// <summary>从当前不透明度平滑过渡到 <paramref name="to"/>;结束后执行回调。</summary>
    private void StartWindowFade(byte to, int durationMs, Action? onCompleted)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var timer = _fadeTimer ??= CreateFadeTimer();
        timer.Stop();
        _fadeFrom = _windowAlpha;
        _fadeTo = to;
        _fadeDurationMs = Math.Max(1, durationMs);
        _fadeStartTicks = Environment.TickCount64;
        _fadeCompleted = onCompleted;
        if (_fadeFrom == _fadeTo)
        {
            _fadeCompleted = null;
            onCompleted?.Invoke();
            return;
        }
        NativeMethods.SetWindowAlpha(hwnd, _fadeFrom);
        timer.Start();
    }

    private DispatcherQueueTimer CreateFadeTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (App.IsExiting)
            {
                CancelWindowFade();
                return;
            }
            var progress = Math.Min(1.0, (Environment.TickCount64 - _fadeStartTicks) / (double)_fadeDurationMs);
            // ease-out:开头快、结尾缓,收放都不显得生硬
            var eased = 1 - Math.Pow(1 - progress, 3);
            _windowAlpha = (byte)Math.Clamp((int)Math.Round(_fadeFrom + (_fadeTo - _fadeFrom) * eased), 0, 255);
            NativeMethods.SetWindowAlpha(hwnd, _windowAlpha);
            if (progress < 1.0) return;
            timer.Stop();
            var completed = _fadeCompleted;
            _fadeCompleted = null;
            completed?.Invoke();
        };
        return timer;
    }

    /// <summary>
    /// 焦点是否正被复制直达浮窗持有。只认这一个浮窗:
    /// 托盘菜单、设置窗口、文件选择器等仍按原有语义收起剪贴板窗口。
    /// </summary>
    private static bool IsFocusTakenByLinkToast()
    {
        try
        {
            if (App.LinkToast is not { } toast) return false;
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground == IntPtr.Zero) return false;
            return WinRT.Interop.WindowNative.GetWindowHandle(toast) == foreground;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 复制直达浮窗关闭后回调:窗口若仍可见却已不是前台(焦点被浮窗接走后没还回来),
    /// 重新走一遍失焦隐藏判定,避免窗口以"可见但在后台"的状态长期滞留。
    /// </summary>
    public void RequestHideIfBackground()
    {
        try
        {
            if (App.IsExiting || IsTopmost) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (!NativeMethods.IsWindowVisible(hwnd)) return;
            // 静默浮窗永远不是前台,不能拿"前台是不是我"来判断;它只在这时被调用
            // (复制直达浮窗关闭),此时收起是对的。
            if (_silentShown)
            {
                HideSilently();
                return;
            }
            if (NativeMethods.GetForegroundWindow() == hwnd) return;
            _hidePending = true;
            EnsureHideTimer();
            _hideTimer!.Start();
        }
        catch (Exception ex)
        {
            Log.Error("浮窗关闭后重判剪贴板窗口隐藏失败", ex);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    //  静默浮窗:不抢焦点地显示 / 按键转发 / 不抢焦点地粘贴
    // ══════════════════════════════════════════════════════════════════

    /// <summary>用户要求打字(点击搜索框 / Ctrl+F / 打开改名弹窗)后触发:页面据此聚焦搜索框。</summary>
    public event Action? TextInputRequested;

    /// <summary>
    /// 以"不抢焦点"的方式呼出窗口。
    ///
    /// <para>三步缺一不可:①显示前先加 WS_EX_NOACTIVATE(否则 Show 的那一瞬间会先激活一次);
    /// ②用不激活的方式显示(AppWindow.Show(false) / SW_SHOWNOACTIVATE);
    /// ③用 SWP_NOACTIVATE 调整 Z 序(不加的话 SetWindowPos 会顺手把窗口激活)。</para>
    ///
    /// <para>注意这里**不再**调用 Activate() / SetForegroundWindow() —— 那正是"抢焦点"的来源。</para>
    /// </summary>
    private void ShowSilently()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _hideTimer?.Stop();
            _hidePending = false;

            // 淡出途中又被呼出:取消这次隐藏,后面从当前不透明度反向淡入
            _fadeOutPending = false;

            // 窗口从隐藏状态出现时先置为全透明再显示:否则会先闪一帧不透明的窗口,再从头淡入
            var wasVisible = NativeMethods.IsWindowVisible(hwnd);
            var fadeIn = !wasVisible || _windowAlpha < 255;
            if (!wasVisible)
            {
                _fadeTimer?.Stop();
                _fadeCompleted = null;
                _windowAlpha = 0;
                NativeMethods.SetWindowAlpha(hwnd, 0);
            }

            ApplyToolWindowStyle();
            NativeMethods.SetNoActivate(hwnd);
            _suppressMouseActivate = true;

            // 此刻前台仍是目标应用,抓到的就是真正的粘贴目标
            CapturePasteTarget();
            PositionAtShow();

            try
            {
                AppWindow.Show(false);   // WinUI 自带的不激活显示
            }
            catch
            {
                // 老运行时没有该重载:退回普通显示,再用 SetWindowPos 压住激活
                AppWindow.Show();
            }
NativeMethods.SetWindowPos(
    hwnd,
    NativeMethods.HwndTopmost,   // 原来是 IsTopmost ? HwndTopmost : HwndTop
    0, 0, 0, 0,
    NativeMethods.SwpNoSize | NativeMethods.SwpNoMove |
    NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);


            _silentShown = true;
            _silentForeground = NativeMethods.GetForegroundWindow();
            InstallSilentHooks();
            if (fadeIn) StartWindowFade(255, WindowFadeInMs, null);
            Shown?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("静默显示剪贴板窗口失败", ex);
        }
    }

    /// <summary>
    /// 用户在静默浮窗里点了搜索框:清掉 WS_EX_NOACTIVATE,把激活交给系统。
    ///
    /// <para>调用点在子类化过程里,紧跟 WM_MOUSEACTIVATE 返回 MA_ACTIVATE —— 系统随后会自己
    /// 把窗口拉到前台、重建焦点与输入法上下文,不需要也不应该再 AttachThreadInput 插手。</para>
    /// </summary>
    private void EnterInputModeByClick(IntPtr hwnd)
    {
        try
        {
            _silentShown = false;
            _suppressMouseActivate = false;
            RemoveSilentHooks();
            NativeMethods.ClearNoActivate(hwnd);
            // 从这一刻起又回到"会失焦"的普通窗口,保护期照旧
            _showGuardUntil = DateTime.UtcNow.AddMilliseconds(300);
            // WM_ACTIVATE 还没到,此刻设焦点会被系统的激活流程覆盖;
            // 排到队列末尾(低优先级),等激活真正完成再把焦点交给搜索框。
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => TextInputRequested?.Invoke());
        }
        catch (Exception ex)
        {
            Log.Error("点击搜索框转入输入模式失败", ex);
        }
    }

    /// <summary>
    /// 转入"可输入"状态:清掉 WS_EX_NOACTIVATE,把前台与键盘焦点拿回来。
    ///
    /// <para>为什么必须真的激活而不是"把按键转发给 ViewModel":低级键盘钩子只拿得到 vkCode,
    /// 没有 WM_CHAR、没有输入法组合、没有光标与选区 —— 中文输入法根本无从谈起。
    /// 用户明确要打字时(点搜索框 / Ctrl+F / 打开改名弹窗),激活是唯一正确的做法。</para>
    /// </summary>
    public void BeginTextInput()
    {
        if (!_silentShown) return;   // 已经激活过,重复调用会把焦点来回抢
        _switchingMode = true;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _silentShown = false;
            _suppressMouseActivate = false;
            RemoveSilentHooks();
            NativeMethods.ClearNoActivate(hwnd);
            NativeMethods.ShowWindow(hwnd, 5 /* SW_SHOW */);

            // 这里多半是"窗口还不是前台"的上下文(Ctrl+F 是钩子转发的,鼠标点击则刚收到输入),
            // 裸 SetForegroundWindow 会被前台锁定拒绝 —— 走带 AttachThreadInput 的激活,
            // 仍失败再用空 Alt 那招兜底。
            if (!NativeMethods.ActivateWindow(hwnd) && NativeMethods.GetForegroundWindow() != hwnd)
            {
                NativeMethods.ForceForeground(hwnd);
            }
            if (NativeMethods.GetForegroundWindow() != hwnd)
            {
                Log.Warn($"转入输入模式后仍未拿到前台 hwnd={hwnd}, fg={NativeMethods.GetForegroundWindow()}");
            }

            // 从这一刻起又回到"会失焦"的普通窗口,保护期照旧
            _showGuardUntil = DateTime.UtcNow.AddMilliseconds(250);
            TextInputRequested?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("切换为可输入状态失败", ex);
        }
        finally
        {
            _switchingMode = false;
        }
    }

    /// <summary>收起静默浮窗:焦点从未离开目标应用,所以不需要任何回焦动作。</summary>
    private void HideSilently()
    {
        if (_hiding) return;
        _hiding = true;
        try
        {
            RemoveSilentHooks();
            _silentShown = false;
            PersistWindowSize();
            HideWindow(animate: true);
        }
        catch (Exception ex)
        {
            Log.Error("隐藏静默浮窗失败", ex);
        }
        finally
        {
            _hiding = false;
        }
    }

    /// <summary>
    /// 安装静默期间的两个监听:低级键盘钩子(窗口不激活就收不到键盘)与前台变化监听
    /// (Deactivated 在不激活的窗口上永远不会触发)。
    /// 两者都只在窗口可见且未激活时存在,避免常驻全局钩子拖慢系统输入。
    /// </summary>
    private void InstallSilentHooks()
    {
        try
        {
            if (_keyboardHook == IntPtr.Zero)
            {
                _keyboardHookProc = OnKeyboardHook;
                _keyboardHook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WhKeyboardLl, _keyboardHookProc,
                    NativeMethods.GetModuleHandle(null), 0);
                if (_keyboardHook == IntPtr.Zero)
                {
                    Log.Warn($"低级键盘钩子安装失败(win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})," +
                             "静默模式下方向键/回车不可用,需按 Ctrl+F 转为普通窗口");
                }
            }

            if (_foregroundHook == IntPtr.Zero)
            {
                _foregroundHookProc = OnForegroundChanged;
                _foregroundHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EventSystemForeground, NativeMethods.EventSystemForeground,
                    IntPtr.Zero, _foregroundHookProc, 0, 0,
                    NativeMethods.WineventOutofcontext);
                if (_foregroundHook == IntPtr.Zero)
                {
                    Log.Warn("前台变化监听安装失败,静默浮窗不会自动收起");
                }
            }

            if (_mouseHook == IntPtr.Zero)
            {
                _mouseHookProc = OnMouseHook;
                _mouseHook = NativeMethods.SetWindowsHookEx(
                    NativeMethods.WhMouseLl, _mouseHookProc,
                    NativeMethods.GetModuleHandle(null), 0);
                if (_mouseHook == IntPtr.Zero)
                {
                    Log.Warn($"低级鼠标钩子安装失败(win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()})," +
                             "点击窗口外不会收起浮窗");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("安装静默浮窗监听失败", ex);
        }
    }

    private void RemoveSilentHooks()
    {
        try
        {
            if (_keyboardHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_keyboardHook);
                _keyboardHook = IntPtr.Zero;
                _keyboardHookProc = null;
            }
            // 收起时清空:残留的记录会让下次显示后的第一颗 KEYUP 被无故吞掉
            _swallowedKeys.Clear();
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
                _foregroundHookProc = null;
            }
            if (_mouseHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
                _mouseHookProc = null;
            }
        }
        catch (Exception ex)
        {
            Log.Error("卸载静默浮窗监听失败", ex);
        }
    }

    /// <summary>
    /// 低级键盘钩子:只在静默(未激活)期间工作。
    ///
    /// <para><b>回调里只做判断,绝不做活</b>:低级钩子超过 LowLevelHooksTimeout(默认 300ms)
    /// 不返回就会被系统静默摘掉,表现是"用着用着快捷键就失灵了"。所以这里只读 vkCode、
    /// 判一下该不该吞,真正处理(XAML 选中、滚动、写剪贴板)全部丢回 UI 队列。</para>
    ///
    /// <para>规则:①自己关心的按下与抬起**都吞**(返回 1),只吞按下会漏一个孤立 KEYUP 给目标应用;
    /// ②不关心的原样放行,用户在目标应用里打字不受影响;③注入来的按键(LlkhfInjected)绝不截获,
    /// 否则我们自己 SendInput 的 Ctrl+V 会绕回来再触发一次粘贴。</para>
    /// </summary>
    private IntPtr OnKeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        var message = (int)wParam;
        var isDown = message is NativeMethods.WmKeyDown or NativeMethods.WmSysKeyDown;
        var isUp = message is NativeMethods.WmKeyUp or NativeMethods.WmSysKeyUp;
        if ((!isDown && !isUp) || !_silentShown)
        {
            return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        try
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & NativeMethods.LlkhfInjected) != 0)
            {
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            // 抬起:只有"按下时吞过"的那一颗才吞,别把用户正常按键的抬起也吃掉
            if (isUp)
            {
                return _swallowedKeys.Remove(info.vkCode)
                    ? new IntPtr(1)
                    : NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            var key = (VirtualKey)info.vkCode;

            // 用户开始打字 = 他要用的是键盘,不是这个浮窗:收起浮窗,并把这一下按键
            // 原样放行给目标应用(吞掉的话用户刚敲的字符就丢了)。
            // 带 Ctrl/Alt/Win 的组合不算(Ctrl+C、Alt+Tab 是目标应用的快捷键,不该关窗);
            // 空格不算(拾取模式下空格是看大图);大图预览开着时按键归预览用。
            if (!IsChordKey() && !IsViewerOpen && IsTypingKey(key))
            {
                DispatcherQueue.TryEnqueue(HideSilently);
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            if (!ShouldSwallowInPickMode(key))
            {
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            _swallowedKeys.Add(info.vkCode);
            DispatcherQueue.TryEnqueue(() => DispatchSilentKey(key));
            return new IntPtr(1);   // 吞掉:不再传给目标应用
        }
        catch (Exception ex)
        {
            Log.Error("静默键盘钩子处理失败", ex);
        }

        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    /// <summary>大图预览是否开着(由页面在开/关时同步过来)。钩子据此决定要不要吞 Ctrl+C 这类键。</summary>
    public bool IsViewerOpen { get; set; }

    /// <summary>
    /// 拾取模式下要不要吞这个键。**纯判断,不碰任何 XAML**。
    /// 只覆盖确实由本窗口消费的键:方向键/翻页/首尾、空格(看图)、回车(粘贴)、Esc、Ctrl+F、Ctrl+1~9。
    /// </summary>
    private bool ShouldSwallowInPickMode(VirtualKey key)
    {
        var ctrl = IsKeyDown(VirtualKey.Control);
        if (ctrl)
        {
            // Ctrl+F 搜索、Ctrl+1~9 快速粘贴;大图预览开着时再接管 Ctrl+C / Ctrl+S
            if (key == VirtualKey.F || IsDigitKey(key)) return true;
            return IsViewerOpen && key is VirtualKey.C or VirtualKey.S;
        }

        // 大图预览开着时 +/- 是缩放
        if (IsViewerOpen && key is VirtualKey.Add or VirtualKey.Subtract
            or (VirtualKey)187 or (VirtualKey)189)
        {
            return true;
        }

        return key is VirtualKey.Up or VirtualKey.Down
            or VirtualKey.PageUp or VirtualKey.PageDown
            or VirtualKey.Home or VirtualKey.End
            or VirtualKey.Space or VirtualKey.Enter or VirtualKey.Escape;
    }

    private static bool IsDigitKey(VirtualKey key) => key switch
    {
        >= VirtualKey.Number1 and <= VirtualKey.Number9 => true,
        >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad9 => true,
        _ => false,
    };

    /// <summary>Ctrl / Alt / Win 是否按着。Shift 不算 —— Shift+字母仍然是在打字(大写)。</summary>
    private static bool IsChordKey() =>
        NativeMethods.IsPhysicallyDown(0x11 /* VK_CONTROL */) ||
        NativeMethods.IsPhysicallyDown(0x12 /* VK_MENU */) ||
        NativeMethods.IsPhysicallyDown(0x5B /* VK_LWIN */) ||
        NativeMethods.IsPhysicallyDown(0x5C /* VK_RWIN */);

    /// <summary>
    /// 这一颗键是不是"用户在打字/编辑文本"。是的话浮窗该让路:收起,按键放行。
    /// 空格不算 —— 拾取模式下空格是"看大图"。
    /// </summary>
    private static bool IsTypingKey(VirtualKey key) => key switch
    {
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => true,
        >= VirtualKey.A and <= VirtualKey.Z => true,
        >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => true,
        // 编辑键:用户在目标应用里退格/删除/Tab 缩进,浮窗同样该让路
        VirtualKey.Back or VirtualKey.Delete or VirtualKey.Tab => true,
        (VirtualKey)186 or (VirtualKey)187 or (VirtualKey)188 or (VirtualKey)189
            or (VirtualKey)190 or (VirtualKey)191 or (VirtualKey)192
            or (VirtualKey)219 or (VirtualKey)220 or (VirtualKey)221 or (VirtualKey)222 => true,
        _ => false,
    };

    /// <summary>按键的实际处理(已在 UI 队列里执行,可以安全操作 XAML)。</summary>
    private void DispatchSilentKey(VirtualKey key)
    {
        if (!_silentShown) return;   // 排队期间窗口已经收起了
        try
        {
            var ctrl = IsKeyDown(VirtualKey.Control);
            var shift = IsKeyDown(VirtualKey.Shift);

            // 页面先处理:大图预览(Esc 关图)、上下/翻页、空格看图、回车粘贴、Ctrl+数字
            if (MainPage is { } page && page.TryHandleSilentKey(key, ctrl, shift)) return;

            // Ctrl+F:明确要搜索 → 转入输入模式(激活 + 聚焦搜索框)
            if (ctrl && key == VirtualKey.F)
            {
                BeginTextInput();
                return;
            }

            // Esc:页面没接手(没开大图) → 收起浮窗
            if (key == VirtualKey.Escape)
            {
                HideSilently();
            }
        }
        catch (Exception ex)
        {
            Log.Error("静默按键处理失败", ex);
        }
    }

    /// <summary>
    /// 按键是否按下。用 GetAsyncKeyState 的物理状态而不是线程键盘状态:
    /// 钩子回调与消息队列之间差一拍,读线程状态会把 Ctrl+F 判成"没按 Ctrl"。
    /// </summary>
    private static bool IsKeyDown(VirtualKey key) =>
        NativeMethods.IsPhysicallyDown((int)key);

    /// <summary>
    /// 前台窗口变化 → 相当于原来的 Deactivated:用户去别的应用了,浮窗就该收起。
    ///
    /// <para>WS_EX_NOACTIVATE 的窗口永远不会收到 Deactivated,只能靠这个监听补上。
    /// 判定要点:只认"前台换成了一个不是我们的窗口";自己进程的窗口(设置页、复制直达浮窗)
    /// 不算用户离开,置顶模式下更是永不自动收起。</para>
    /// </summary>
    private void OnForegroundChanged(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!_silentShown || _hiding || App.IsExiting) return;
        try
        {
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground == IntPtr.Zero) return;
            // 前台没变(还是呼出时那个目标窗口)
            if (NativeMethods.IsSameRootWindow(foreground, _silentForeground)) return;
            // 换成了自己进程的窗口(设置页/复制直达浮窗/托盘菜单)
            if (IsOwnProcessWindow(foreground)) return;
            if (IsFocusTakenByLinkToast()) return;
            if (IsTopmost) return;   // 用户要求常驻,不自动收起

            HideSilently();
        }
        catch (Exception ex)
        {
            Log.Error("前台变化处理失败", ex);
        }
    }

    private static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>
    /// 低级鼠标钩子:点窗口外收起浮窗。
    ///
    /// <para>为什么前台监听不够:用户点回**同一个**目标窗口时前台根本没变,
    /// 收不到任何 EVENT_SYSTEM_FOREGROUND —— 但用户的本意就是"不用了,收起吧"。
    /// 鼠标钩子按坐标判断,能覆盖这种情况。</para>
    ///
    /// <para>点在自己窗口上(包括自家弹出层)一律放过;这一下点击**不吞**,
    /// 收起之后它照常落到下面的目标应用上。</para>
    /// </summary>
    private IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_silentShown || _hiding || IsTopmost)
        {
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        var message = (int)wParam;
        if (message is not (NativeMethods.WmLButtonDown or NativeMethods.WmRButtonDown or NativeMethods.WmMButtonDown))
        {
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        try
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var hit = NativeMethods.WindowFromPoint(info.pt);
            if (hit != IntPtr.Zero)
            {
                // 点在自家窗口或自家弹出层(右键菜单、大图预览)上:不算"点外面"
                var root = NativeMethods.GetRootWindow(hit);
                if (root != IntPtr.Zero && IsOwnProcessWindow(root)) 
                {
                    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }
            }
            HideSilently();
        }
        catch (Exception ex)
        {
            Log.Error("静默鼠标钩子处理失败", ex);
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>当前是否置顶(始终在最前)。</summary>
    public bool IsTopmost { get; private set; }

    /// <summary>
    /// 当前是否处于拾取模式:窗口带 WS_EX_NOACTIVATE 显示,从未被激活,
    /// 只有鼠标点击可用(键盘由低级钩子转发)。此时不要去抢 XAML 焦点。
    /// </summary>
    public bool IsPickMode => _silentShown;

    /// <summary>置顶状态变化(on 置顶 / off 取消)。</summary>
    public event Action<bool>? TopmostChanged;

    /// <summary>切换窗口置顶(始终在最前)。</summary>
    public void ToggleTopmost()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var topmost = !IsTopmost;
            // 置顶需要改变 Z 序:不能传 SWP_NOZORDER(0x0004)。
            // SWP_NOACTIVATE 必须带上 —— 静默浮窗里切置顶不该顺手把前台抢过来。
            NativeMethods.SetWindowPos(
                hwnd,
                topmost ? NativeMethods.HwndTopmost : NativeMethods.HwndNotTopmost,
                0, 0, 0, 0,
                0x0001 /* SWP_NOSIZE */ | 0x0002 /* SWP_NOMOVE */ | NativeMethods.SwpNoActivate);
            IsTopmost = topmost;
            TopmostChanged?.Invoke(topmost);
        }
        catch (Exception ex)
        {
            Log.Error("切换置顶失败", ex);
        }
    }

    /// <summary>
    /// 切换显示/隐藏(托盘左键/双击/热键):取消挂起的失焦隐藏,再按当前状态切换。
    ///
    /// <para>呼出一律走 <see cref="ShowSilently"/>(不抢焦点)。判断"该收还是该开"也不能再用
    /// "我是不是前台" —— 静默浮窗从来不是前台,那样写会导致热键永远只能开不能关。</para>
    /// </summary>
    public void ToggleVisibility()
    {
        var hidePending = _hidePending;
        _hideTimer?.Stop();
        _hidePending = false;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var isVisible = NativeMethods.IsWindowVisible(hwnd);
            var isForeground = NativeMethods.GetForegroundWindow() == hwnd;

            // 可见且(静默浮窗 / 已激活并占据前台) → 这次热键是"收起";
            // 已隐藏、待隐藏、或可见但被别的窗口压到后台 → "呼出"。
            var shouldShow = !isVisible || hidePending || (!_silentShown && !isForeground);
            if (!shouldShow)
            {
                if (_silentShown)
                {
                    // 焦点从未离开目标应用,收起不需要回焦
                    HideSilently();
                }
                else
                {
                    PersistWindowSize();
                    HideWindow(animate: true);
                    // 热键/托盘切换隐藏:把焦点还给呼出前的窗口与输入框,避免聚焦状态丢失
                    // (窗口已隐藏,不阻塞 UI 线程等自然恢复)
                    _ = RestorePreviousFocusAsync();
                }
            }
            else
            {
                ShowSilently();
            }
        }
        catch (Exception ex)
        {
            Log.Error("切换剪贴板窗口失败", ex);
        }
    }

    /// <summary>显式显示剪贴板窗口(应用启动/二次启动/唤醒时)。同样不抢焦点。</summary>
    public void ShowWindow()
    {
        ShowSilently();
    }

    private Views.ClipboardMainPage? MainPage => Content as Views.ClipboardMainPage;

    /// <summary>显示并直接切换至即时互传标签页。</summary>
    public void ShowTransferTab()
    {
        ShowWindow();
        MainPage?.SelectTab(5);
    }

    /// <summary>显示并直接切换至全部剪贴板记录标签页。</summary>
    public void ShowClipboardTab()
    {
        ShowWindow();
        MainPage?.SelectTab(0);
    }

    /// <summary>在本窗口抢走前台之前保存粘贴目标及其精确焦点。</summary>
    public void CapturePasteTarget()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var foreground = NativeMethods.GetForegroundWindow();
        var target = NativeMethods.GetRootWindow(foreground);
        if (target == IntPtr.Zero || target == hwnd || !NativeMethods.IsWindow(target)) return;

        // 窗口合法性校验:不是所有"可见窗口"都适合当粘贴目标。
        // 参考 CopyQ 的 isAltTabWindow:排除 DWM cloaked(用户看不见但仍 IsWindowVisible)、
        // 工具窗口(WS_EX_TOOLWINDOW)与无标题的空壳窗口。
        // 不做这层过滤时,呼出瞬间可能抓到输入法候选栏、屏幕键盘、托盘气泡这类
        // "看得见却无法粘贴"的辅助窗口,粘贴会注入到错误目标而用户完全无从察觉。
        if (!NativeMethods.IsValidPasteTarget(target))
        {
            Log.Debug($"粘贴目标被过滤:target={target} 类={NativeMethods.GetWindowClassName(target)}");
            return;
        }

        _pasteTarget = target;
        _pasteFocus = NativeMethods.GetFocusedControl();
        // UIA 焦点在后台线程异步补齐:它与 _pasteFocus(纯 Win32,已完成)是互补的两条回焦路径,
        // 用户从呼出到双击粘贴之间通常有数百毫秒,足够它返回;没返回就只用 Win32 路径。
        StartAutomationFocusCapture(target);

        Log.Debug($"粘贴目标已捕获:target={_pasteTarget}, focus={_pasteFocus}, uia=待解析");
    }

    /// <summary>UIA 焦点解析超过该耗时即记日志(仅用于诊断,不阻塞任何调用方)。</summary>
    private const int AutomationFocusSlowMs = 500;

    /// <summary>解析持续超过该耗时即判定为"卡在跨进程调用里"并告警(毫秒)。</summary>
    private const int UiaCaptureStuckMs = 3000;

    private readonly SemaphoreSlim _uiaCaptureSignal = new(0);
    private Thread? _uiaCaptureWorker;
    private IntPtr _uiaCaptureRequestTarget;
    private long _uiaCaptureRequestSeq;
    private bool _uiaCaptureWorkerBusy;
    /// <summary>工作线程开始本次解析的时刻(TickCount64);空闲时为 0。</summary>
    private long _uiaCaptureBusySinceTicks;
    /// <summary>已投递但尚未被工作线程取走的请求(1=有);合并连续呼出,避免信号量积压。</summary>
    private bool _uiaCapturePending;
    private bool _uiaCaptureStuckLogged;

    /// <summary>
    /// 异步解析呼出前的 UIA 焦点,刻意不阻塞 UI 线程。
    ///
    /// <see cref="CaptureAutomationFocus"/> 是一次跨进程 UIA 调用:目标窗口不响应消息时会永久阻塞,
    /// 且没有可控的超时/取消。此前它同步跑在 UI 线程上,等于把"Alt+V 呼出"以及其后的剪贴板监听、
    /// 托盘、热键一起交给目标窗口的心情(资源管理器窗口卡住就足以触发)。
    /// 现在改为投递给单一常驻工作线程:UI 线程立即返回,拿到结果就填 <see cref="_pasteAutomationFocus"/>,
    /// 拿不到(或对方卡住)时该字段保持 null,粘贴自动退回 Win32 焦点路径,功能不受影响。
    ///
    /// 复用同一个线程而不是每次新建:UIA 调用一旦卡死,该线程会永久阻塞,
    /// 每次呼出都新建等于每次按键泄漏一个线程。
    /// </summary>
    private void StartAutomationFocusCapture(IntPtr target)
    {
        EnsureUiaCaptureWorker();
        var needRelease = false;
        lock (_automationFocusSync)
        {
            if (_uiaCaptureWorkerBusy && !_uiaCaptureStuckLogged && _uiaCaptureBusySinceTicks != 0 &&
                Environment.TickCount64 - _uiaCaptureBusySinceTicks >= UiaCaptureStuckMs)
            {
                // 上一次解析迟迟不返回,说明它已卡在跨进程调用里;这条日志是排查"呼出后无响应"的线索。
                // 用时间阈值而不是"一忙就报":连续快速按两次 Alt+V 也会撞上 busy,那属于正常节奏。
                _uiaCaptureStuckLogged = true;
                Log.Warn($"UIA 焦点解析已持续 {UiaCaptureStuckMs}ms 未返回(目标窗口未响应消息),本次呼出不再等待");
            }
            // 每次呼出都覆盖请求内容(最新目标永远优先),但只投递一次信号:
            // 否则工作线程卡住期间每按一次 Alt+V 就攒一个信号,它一旦解卡会连做几十次无效查询。
            var alreadyPending = _uiaCapturePending;
            _uiaCapturePending = true;
            _uiaCaptureRequestTarget = target;
            _uiaCaptureRequestSeq++;
            // 清掉上一轮的解析结果:新目标尚未解析完,旧元素属于别的窗口,不能拿来回焦
            _pasteAutomationFocus = null;
            if (!alreadyPending) needRelease = true;
        }
        if (needRelease) _uiaCaptureSignal.Release();
    }

    private void EnsureUiaCaptureWorker()
    {
        lock (_automationFocusSync)
        {
            if (_uiaCaptureWorker is not null) return;
            var worker = new Thread(UiaCaptureLoop)
            {
                // 该线程可能永久卡在跨进程调用上,必须后台化,否则会拖住进程退出
                IsBackground = true,
                Name = "NexClip.UiaFocusProbe",
            };
            worker.SetApartmentState(ApartmentState.MTA);
            _uiaCaptureWorker = worker;
            worker.Start();
        }
    }

    private void UiaCaptureLoop()
    {
        while (true)
        {
            _uiaCaptureSignal.Wait();
            IntPtr target;
            long seq;
            lock (_automationFocusSync)
            {
                // 请求已在手,清掉待处理标记:此后新的呼出才会再次投递信号
                _uiaCapturePending = false;
                target = _uiaCaptureRequestTarget;
                seq = _uiaCaptureRequestSeq;
                _uiaCaptureWorkerBusy = true;
                _uiaCaptureBusySinceTicks = Environment.TickCount64;
            }

            var started = Environment.TickCount64;
            AutomationElement? focus = null;
            try
            {
                focus = CaptureAutomationFocus(target);
                if (IsTransientBrowserHotkeyFocus(focus) &&
                    TryGetTrackedAutomationFocus(target, out var trackedFocus))
                {
                    focus = trackedFocus;
                }
            }
            catch
            {
                // 元素随目标应用导航/退出失效:保持 null,让粘贴退回 Win32 回焦
            }

            var elapsed = Environment.TickCount64 - started;
            lock (_automationFocusSync)
            {
                _uiaCaptureWorkerBusy = false;
                _uiaCaptureBusySinceTicks = 0;
                _uiaCaptureStuckLogged = false;
                // 过期请求丢弃:期间用户已再次呼出,结果属于更早的目标窗口
                if (seq == _uiaCaptureRequestSeq && _pasteTarget == target)
                {
                    _pasteAutomationFocus = focus;
                }
            }
            if (elapsed >= AutomationFocusSlowMs)
            {
                Log.Debug($"UIA 焦点解析耗时 {elapsed}ms(目标未响应时会拖慢回焦精度): {DescribeAutomationElement(focus)}");
            }
        }
    }

    /// <summary>
    /// 取当前有效的 UIA 焦点快照(可能为 null:尚未解析完、解析失败或已过期)。
    /// 与后台解析线程共用同一把锁,避免读到写了一半的状态。
    /// </summary>
    private AutomationElement? GetPasteAutomationFocus()
    {
        lock (_automationFocusSync)
        {
            return _pasteAutomationFocus;
        }
    }

    private static AutomationElement? CaptureAutomationFocus(IntPtr target)
    {
        // 先用 AutomationElement.FocusedElement 取全局焦点:这是一次轻量查询(实测 2~3ms),
        // 而且绝大多数情况下它就是答案。
        // 原实现反过来:先在目标窗口内做一次 Descendants 全量搜索(实测 347ms),
        // 每次呼出都要为一次粘贴付这个代价 —— 而粘贴路径本身只有几百毫秒的预算。
        try
        {
            var focusedElement = AutomationElement.FocusedElement;
            if (focusedElement is not null &&
                focusedElement.Current.IsKeyboardFocusable &&
                IsUnderRoot(focusedElement, target))
            {
                return focusedElement;
            }
        }
        catch
        {
            // 焦点元素在受保护进程或已失效,退回下面的搜索
        }

        // 焦点不在目标窗口内(例如被输入法候选窗或托盘接走):才做一次限定范围的搜索。
        // 失败一律视为"拿不到",由调用方退回 Win32 焦点路径。
        try
        {
            var root = AutomationElement.FromHandle(target);
            if (root is null) return null;
            return root.FindFirst(
                TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true),
                    new PropertyCondition(AutomationElement.IsKeyboardFocusableProperty, true)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>UIA 元素是否属于指定顶层窗口(按最近的原生窗口句柄求根比较)。</summary>
    private static bool IsUnderRoot(AutomationElement element, IntPtr target)
    {
        var root = GetAutomationRootWindow(element);
        return NativeMethods.IsSameRootWindow(root, target);
    }

    private void TryTrackCurrentAutomationFocus()
    {
        try
        {
            if (AutomationElement.FocusedElement is { } focused)
            {
                TrackExternalAutomationFocus(focused, new AutomationFocusChangedEventArgs(0, 0));
            }
        }
        catch
        {
            // 初始焦点可能在受保护或正在退出的进程中。
        }
    }

    /// <summary>相邻两次 UIA 焦点跟踪的最小间隔:拖动/连续 Tab 时焦点事件可能每秒几十次。</summary>
    private long _lastAutomationTrackTicks;

    private void TrackExternalAutomationFocus(object sender, AutomationFocusChangedEventArgs _)
    {
        if (sender is not AutomationElement element) return;

        // 节流:连续焦点变化(拖动滚动、Tab 连按)时不必每次都做跨进程查询,
        // 缓存只需要"最近一次外部焦点",120ms 的粒度完全够用。
        var nowTicks = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastAutomationTrackTicks);
        if (nowTicks - last < 120) return;
        Interlocked.Exchange(ref _lastAutomationTrackTicks, nowTicks);

        try
        {
            if (element.Current.ProcessId == Environment.ProcessId ||
                !element.Current.IsKeyboardFocusable ||
                IsTransientBrowserHotkeyFocus(element))
            {
                return;
            }

            var root = GetAutomationRootWindow(element);
            if (root == IntPtr.Zero) return;
            lock (_automationFocusSync)
            {
                _lastExternalAutomationFocus = element;
                _lastExternalAutomationRoot = root;
            }
        }
        catch
        {
            // UIA 元素会随目标应用导航/退出失效,下次焦点事件会刷新缓存。
        }
    }

    private bool TryGetTrackedAutomationFocus(IntPtr target, out AutomationElement? element)
    {
        lock (_automationFocusSync)
        {
            if (_lastExternalAutomationFocus is not null &&
                NativeMethods.IsSameRootWindow(_lastExternalAutomationRoot, target))
            {
                element = _lastExternalAutomationFocus;
                return true;
            }
        }
        element = null;
        return false;
    }

    private static bool IsTransientBrowserHotkeyFocus(AutomationElement? element)
    {
        if (element is null) return false;
        try
        {
            return element.Current.ClassName == "BrowserAppMenuButton";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 求 UIA 元素所属的顶层窗口。原实现在每次焦点变化时都沿父链走到顶(最多 64 层跨进程调用),
    /// 一次焦点变化就可能花掉几十到几百毫秒 —— 这正是"打字时整体发顿"的来源之一。
    /// 现在改为:先看元素自身的原生句柄(绝大多数控件都有),有就直接求根返回;
    /// 只有自绘控件(句柄为 0)才继续向上爬,且限制在 8 层以内。
    /// </summary>
    private static IntPtr GetAutomationRootWindow(AutomationElement element)
    {
        var current = element;
        for (var depth = 0; current is not null && depth < 8; depth++)
        {
            int nativeHandle;
            try { nativeHandle = current.Current.NativeWindowHandle; }
            catch { return IntPtr.Zero; }
            if (nativeHandle != 0) return NativeMethods.GetRootWindow(new IntPtr(nativeHandle));
            current = TreeWalker.RawViewWalker.GetParent(current);
        }
        return IntPtr.Zero;
    }

    private static string DescribeAutomationElement(AutomationElement? element)
    {
        if (element is null) return "none";
        try
        {
            return $"{element.Current.ControlType.ProgrammaticName}/{element.Current.ClassName}" +
                   $"/focusable={element.Current.IsKeyboardFocusable}/focused={element.Current.HasKeyboardFocus}";
        }
        catch
        {
            return "unavailable";
        }
    }

    /// <summary>
    /// 把前台与焦点还给呼出前的窗口/输入框(热键/托盘收起时用,粘贴路径自带)。
    /// 先等 Windows 按激活顺序自然恢复,焦点自己回来了就不再插手 ——
    /// 强设焦点会让目标应用的输入法候选栏错位到屏幕左上角,见 <see cref="IsPasteFocusIntact"/>。
    /// </summary>
    private async Task RestorePreviousFocusAsync()
    {
        try
        {
            var target = _pasteTarget;
            if (target == IntPtr.Zero || !NativeMethods.IsWindow(target)) return;
            if (!NativeMethods.IsSameRootWindow(NativeMethods.GetForegroundWindow(), target))
            {
                NativeMethods.ActivateWindow(target);
            }
            await WaitForForegroundAsync(target, 300);
            // 恢复焦点只是锦上添花:同样放进线程池并限时,绝不阻塞 UI 线程。
            var automationFocus = GetPasteAutomationFocus();
            var isChromium = NativeMethods.IsChromiumWindow(target);
            var restoreTask = Task.Run(() =>
            {
                if (IsPasteFocusIntact(target, _pasteFocus, automationFocus, isChromium)) return;
                TryRestorePasteFocus(target, _pasteFocus, automationFocus, isChromium);
            });
            if (await Task.WhenAny(restoreTask, Task.Delay(FocusRestoreTimeoutMs)) != restoreTask)
            {
                Log.Warn($"恢复呼出前焦点超时({FocusRestoreTimeoutMs}ms),放弃回焦");
            }
        }
        catch (Exception ex)
        {
            Log.Error("恢复呼出前焦点失败", ex);
        }
    }

    /// <summary>
    /// 粘贴条目到呼出前的窗口。主路径对齐 PastePaw:写剪贴板 → 隐藏选择窗
    /// → 等 Windows 自然恢复原窗口及输入焦点 → SendInput。自然恢复失败时使用 Ditto 的
    /// 激活目标 + 精确回焦方案兜底,且仅在目标确实成为前台后注入按键。
    /// 双击条目 / 列表选中后按回车 触发。
    /// </summary>
    public async Task PasteItemAsync(ViewModels.HistoryItemViewModel vm, bool plainText = false)
    {
        if (_isPasting) return;
        _isPasting = true;
        try
        {
            var engine = App.Services.Engine;
            if (engine is null) return;
            _hideTimer?.Stop();
            var target = _pasteTarget;
            var focus = _pasteFocus;
            var automationFocus = GetPasteAutomationFocus();
            Log.Debug($"粘贴开始:id={vm.Item.Id}, plainText={plainText}, target={target}, focus={focus}, uia={automationFocus is not null}");

            // 先确认内容真的写进了剪贴板再注入按键。
            // 写入失败(剪贴板被远程控制软件/其它剪贴板工具占用)时若照样发 Ctrl+V,
            // 目标应用贴出的是剪贴板上一次的内容 —— 用户看到"粘贴了,但贴的是别的东西",
            // 这比明确失败糟糕得多。此处的提前返回同时避免了后面无谓的窗口隐藏与回焦。
            var writeStarted = Environment.TickCount64;
            if (!await engine.CopyHistoryItemAsync(vm.Item, plainText: plainText))
            {
                Log.Warn($"粘贴取消:内容未写入剪贴板(id={vm.Item.Id}, 耗时={Environment.TickCount64 - writeStarted}ms)");
                NotifyClipboardUnavailable();
                return;
            }
            Log.Debug($"粘贴:写剪贴板完成 {Environment.TickCount64 - writeStarted}ms");

            // 静默浮窗:焦点一直在目标应用身上,直接注入即可,不必隐藏也不必回焦
            if (_silentShown)
            {
                await PasteSilentlyAsync(target, focus, $"id={vm.Item.Id}");
                return;
            }

            await HideAndInjectPasteAsync(target, focus, automationFocus, $"id={vm.Item.Id}");
        }
        catch (Exception ex)
        {
            Log.Error("粘贴条目失败", ex);
        }
        finally
        {
            _isPasting = false;
        }
    }

    /// <summary>
    /// 剪贴板被占用导致粘贴/复制无法进行时提示用户。
    /// 占用者优先用写入器实测到的结果(重试期间一直占着的那个进程),它比事后重新查询更准 ——
    /// 后者往往已经查不到,只能显示"其他程序"。
    /// </summary>
    private static void NotifyClipboardUnavailable()
    {
        try
        {
            // 优先用写入器实测到的持锁者;拿不到时用统一措辞描述,不要把"内容所有者"说成"占用者"
            var detail = SourceAppDetector.DescribeClipboardBlocker(ClipboardWriter.LastBlockedBy);
            App.Services.Tray?.Notify("剪贴板暂时不可用",
                $"{detail}，本次操作已取消。请稍后重试。");
        }
        catch
        {
            // 提示失败不影响主流程
        }
    }

    /// <summary>
    /// 批量粘贴:把调用方合并好的文本写入剪贴板,并粘贴到呼出前的窗口。
    /// 合并结果统一按纯文本写入——多条富文本条目的 HTML 各自是完整文档片段,
    /// 硬拼会产生非法嵌套,纯文本是唯一可预期的结果。
    /// </summary>
    public async Task PasteMergedTextAsync(string text)
    {
        if (_isPasting) return;
        _isPasting = true;
        try
        {
            var engine = App.Services.Engine;
            if (engine is null) return;
            _hideTimer?.Stop();
            var target = _pasteTarget;
            var focus = _pasteFocus;
            var automationFocus = GetPasteAutomationFocus();
            Log.Debug($"批量粘贴开始:chars={text.Length}, target={target}, focus={focus}, uia={automationFocus is not null}");
            if (!await engine.WriteMergedTextToClipboardAsync(text))
            {
                Log.Warn("批量粘贴取消:内容未写入剪贴板");
                NotifyClipboardUnavailable();
                return;
            }
            if (_silentShown)
            {
                await PasteSilentlyAsync(target, focus, $"merged({text.Length}字符)");
                return;
            }
            await HideAndInjectPasteAsync(target, focus, automationFocus, $"merged({text.Length}字符)");
        }
        catch (Exception ex)
        {
            Log.Error("批量粘贴失败", ex);
        }
        finally
        {
            _isPasting = false;
        }
    }

    /// <summary>
    /// 静默模式粘贴:窗口从未抢走焦点,所以**不需要隐藏、不需要等前台恢复、不需要回焦**。
    ///
    /// <para>顺序:调用方已写好剪贴板 → 确认目标仍是前台 → 优先 WM_PASTE 直达 →
    /// 否则等修饰键松开后 SendInput → 收起浮窗。热键还按着的修饰键(Alt/Ctrl)必须等它松开,
    /// 否则发出去的会是 Ctrl+Alt+V 之类的组合键。</para>
    /// </summary>
    private async Task<bool> PasteSilentlyAsync(IntPtr target, IntPtr focus, string context)
    {
        if (target == IntPtr.Zero || !NativeMethods.IsWindow(target))
        {
            Log.Warn($"粘贴:呼出前窗口已失效 target={target} ({context})");
            if (!IsTopmost) HideSilently();
            return false;
        }

        // 浮窗显示期间用户可能点了别处,前台已经换人 —— 此时注入会把内容贴进另一个窗口。
        // 这是静默模式唯一需要守卫的地方(旧路径靠"隐藏后前台自然恢复"隐式保证了这一点)。
        var foreground = NativeMethods.GetForegroundWindow();
        if (!NativeMethods.IsSameRootWindow(foreground, target))
        {
            Log.Warn($"粘贴:前台已不是呼出时的目标,取消注入 target={target}, fg={foreground} ({context})");
            if (!IsTopmost) HideSilently();
            return false;
        }

        // 标准编辑控件:WM_PASTE 直达,不依赖前台、不受修饰键影响,成功率最高。
        // 焦点在拾取模式下从未离开目标窗口,所以这里实时查询比用呼出时的快照更准
        // (用户可能在浮窗显示期间用鼠标点过目标窗口里的另一个输入框)。
        var control = NativeMethods.GetFocusedControlOf(target);
        if (control == IntPtr.Zero) control = focus;
        if (control != IntPtr.Zero && control != target &&
            NativeMethods.IsPasteMessageTarget(control) &&
            NativeMethods.TryPasteViaMessage(control))
        {
            Log.Debug($"粘贴:静默 WM_PASTE 直达(窗口未隐藏/焦点未动) control={control}, {context}");
            if (!IsTopmost) HideSilently();
            return true;
        }

        var modifiersReleased = await NativeMethods.WaitForModifiersReleasedAsync(ModifierReleaseTimeoutMs);
        if (!modifiersReleased)
        {
            Log.Warn($"粘贴:等待修饰键释放超时({ModifierReleaseTimeoutMs}ms),仍继续注入 ({context})");
        }

        var injected = App.Services.Settings.PasteKey == "ShiftInsert"
            ? NativeMethods.SendInputShiftInsert()
            : NativeMethods.SendInputCtrlV();

        Log.Debug($"粘贴:静默 SendInput(窗口未隐藏/未回焦) injected={injected}, " +
                  $"modifiersReleased={modifiersReleased}, {context}");

        if (!IsTopmost) HideSilently();
        return injected;
    }

    /// <summary>
    /// 隐藏选择窗 → 等目标窗口与输入焦点自然回归 → 注入粘贴键。
    /// 单条粘贴与批量粘贴共用,保证两条路径的回焦行为完全一致。
    /// </summary>
    /// <returns>是否真正注入了粘贴键(目标失效或未抢到前台时为 false)。</returns>
    private async Task<bool> HideAndInjectPasteAsync(
        IntPtr target, IntPtr focus, AutomationElement? automationFocus, string context)
    {
        NativeMethods.AllKeysUp();
        if (target == IntPtr.Zero || !NativeMethods.IsWindow(target))
        {
            Log.Warn($"粘贴:呼出前窗口已失效 target={target} ({context})");
            return false;
        }

        // ── 置顶模式:窗口全程不隐藏 ────────────────────────────────────
        //
        // 用户开置顶就是要窗口一直可见(对照着连续粘贴)。此前"隐藏后恢复"的做法
        // 必然产生闪烁 —— 那就是"还是会消失一下"的直接原因。
        var wasTopmost = IsTopmost;
        if (wasTopmost)
        {
            // (a) 标准编辑控件:直接发 WM_PASTE。窗口不动、前台不变、焦点不碰。
            var topmostControl = focus != IntPtr.Zero ? focus : NativeMethods.GetFocusedControlOf(target);
            if (topmostControl != IntPtr.Zero &&
                topmostControl != target &&
                NativeMethods.IsPasteMessageTarget(topmostControl) &&
                NativeMethods.TryPasteViaMessage(topmostControl))
            {
                Log.Debug($"粘贴:置顶模式 WM_PASTE 直达(窗口未隐藏/前台未变), control={topmostControl}, {context}");
                return true;
            }

            // (b) 自绘输入框(浏览器/Electron/WebView2)不响应 WM_PASTE,
            // 必须让目标成为前台才能接收 SendInput。但本窗口是 topmost,
            // 切前台后依然浮在最上层 —— 用户不会看到它消失。
            // 且绝不强制回焦:UIA SetFocus 会让目标 TSF 焦点文档与 Win32 焦点脱节,
            // 输入法查不到插入符矩形,候选栏直接飞到屏幕左上角(用户实测反馈)。
            if (!await WaitAndActivateAsync(target, 700))
            {
                Log.Warn($"粘贴:置顶模式下目标未成为前台 target={target}, {context}");
                return false;
            }

            await NativeMethods.WaitForModifiersReleasedAsync(ModifierReleaseTimeoutMs);
            var topmostInjected = App.Services.Settings.PasteKey == "ShiftInsert"
                ? NativeMethods.SendInputShiftInsert()
                : NativeMethods.SendInputCtrlV();
            Log.Debug($"粘贴:置顶模式 SendInput(窗口全程可见/未强制回焦), injected={topmostInjected}, {context}");
            return topmostInjected;
        }

        // 非置顶:隐藏选择窗,让 Windows 按原激活顺序自然恢复目标窗口及其内部焦点。
        // 对 Chromium/Electron 尤其重要:仅 SetForegroundWindow 能恢复顶层窗口,不能保证 DOM 输入框回焦。
        // 先关掉 Windows 的前台锁定超时(参考 Ditto ActivateTarget):
        // 实测这里 natural=False 时,后面的显式激活会被系统静默拒绝,
        // 目标始终回不到前台,注入的按键自然到不了它那里。
        var hidePathLockTimeout = NativeMethods.DisableForegroundLockTimeout();
        bool restoredNaturally;
        var activated = false;
        try
        {
            // 这里必须立即隐藏、不能淡出:后面要等"窗口隐藏后 Windows 按激活顺序恢复目标前台",
            // 窗口还留在屏幕上的话这条自然恢复根本不会发生,粘贴会平白多等一个动画时长。
            HideWindow(animate: false);
            _hidePending = false;
            restoredNaturally = await WaitForForegroundAsync(target, 300);

            // 自然恢复失败时再使用 Ditto 的显式激活方案。
            if (!restoredNaturally)
            {
                activated = NativeMethods.ActivateWindow(target);
                await WaitForForegroundAsync(target, 700);
            }
        }
        finally
        {
            NativeMethods.RestoreForegroundLockTimeout(hidePathLockTimeout);
        }

        // Chromium 判定会枚举目标窗口的全部子窗口(每个子窗口一次跨进程 GetClassName),
        // 一次粘贴里原本要算三遍(回焦判定、回焦兜底、注入键选择)。这里算一次复用到底。
        var isChromium = NativeMethods.IsChromiumWindow(target);

        // 焦点已经自然回到呼出前的输入框时,绝对不要再强设一次:强设焦点会让目标应用的
        // TSF 焦点文档与 Win32 焦点脱节,之后打字候选栏会跳到屏幕左上角
        // (详见 IsPasteFocusIntact / NativeMethods.SetFocusTo 注释)。只在没回焦时兜底。
        // 焦点判定与回焦都可能触发跨进程 UIA 调用(Chromium 的 Automation.Compare、
        // UIA SetFocus)以及 AttachThreadInput —— 三者都没有超时。全部挪到线程池并加硬超时:
        // 拿不到焦点就当作"没回焦",但粘贴本身照常进行,绝不因为回焦失败而卡住 UI 线程。
        var focusIntact = false;
        var focusRestored = false;
        var focusStarted = Environment.TickCount64;
        var focusElapsed = -1L;
        try
        {
            var focusTask = Task.Run(() =>
            {
                if (IsPasteFocusIntact(target, focus, automationFocus, isChromium)) return (Intact: true, Restored: true);
                return (Intact: false, Restored: TryRestorePasteFocus(target, focus, automationFocus, isChromium));
            });
            if (await Task.WhenAny(focusTask, Task.Delay(FocusRestoreTimeoutMs)) == focusTask)
            {
                (focusIntact, focusRestored) = await focusTask;
                focusElapsed = Environment.TickCount64 - focusStarted;
            }
            else
            {
                Log.Warn($"回焦超时({FocusRestoreTimeoutMs}ms 未返回,目标窗口可能无响应),直接注入粘贴键");
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"回焦失败,忽略: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
        }
        await WaitForForegroundAsync(target, 300);
        await Task.Delay(100);
        var foregroundAtInject = NativeMethods.GetForegroundWindow();
        if (!NativeMethods.IsSameRootWindow(foregroundAtInject, target))
        {
            Log.Warn($"粘贴:目标未成为前台,取消按键注入 target={target}, fg={foregroundAtInject} ({context})");
            return false;
        }

        // 注入前必须等用户真正松开修饰键(热键 Alt+V 的 Alt 常常还按着)。
        // 只补发 KEYUP 事件(AllKeysUp)改变不了物理按键状态,叠加后会变成 Ctrl+Alt+V、
        // 或让目标应用收到两次粘贴。CopyQ 同样在注入前做这个等待。
        var modifiersReleased = await NativeMethods.WaitForModifiersReleasedAsync(ModifierReleaseTimeoutMs);
        if (!modifiersReleased)
        {
            // 超时不放弃粘贴:宁可冒按键叠加的风险,也好过让用户觉得"点了没反应"
            Log.Warn($"粘贴:等待修饰键释放超时({ModifierReleaseTimeoutMs}ms),仍继续注入 ({context})");
        }

        // 第一优先:标准编辑控件走 WM_PASTE 直达消息。
        // 它不依赖前台窗口、不受修饰键影响、也不会与用户占用的热键冲突,
        // 是记事本/旧版 Office/各类 Win32 输入框上最可靠的路径。
        // Chromium/Electron 的自绘输入框不响应 WM_PASTE,直接跳过(避免一次无谓的跨进程 SendMessage)。
        string strategy;
        bool injected;
        var focusControl = focus != IntPtr.Zero ? focus : NativeMethods.GetFocusedControlOf(target);
        if (!isChromium && focusControl != IntPtr.Zero && focusControl != target &&
            NativeMethods.IsPasteMessageTarget(focusControl) &&
            NativeMethods.TryPasteViaMessage(focusControl))
        {
            strategy = "WM_PASTE";
            injected = true;
        }
        else
        {
            // 回退:模拟按键。成熟剪贴板管理器会按目标应用选择粘贴键 ——
            // Chromium/Electron 的 contenteditable/ProseMirror 对 Ctrl+V 更可靠,
            // 不能套用全局 Shift+Insert。
            var useCtrlV = isChromium || App.Services.Settings.PasteKey == "CtrlV";
            strategy = isChromium ? "chromium" : "configured";
            injected = useCtrlV
                ? NativeMethods.SendInputCtrlV()
                : NativeMethods.SendInputShiftInsert();
        }

        Log.Debug($"粘贴:{strategy} (natural={restoredNaturally}, activated={activated}, focusIntact={focusIntact}, focusRestored={focusRestored}, " +
                  $"modifiersReleased={modifiersReleased}, injected={injected}, 回焦耗时={focusElapsed}ms, control={focusControl}, {context})");
        return true;
    }

    /// <summary>
    /// 置顶粘贴专用:确保目标窗口成为前台,但**不隐藏本窗口、不强制回焦**。
    ///
    /// 本窗口是 topmost,切前台后依然浮在最上层,用户看不到"消失再出现"。
    /// 先等自然恢复,失败才显式激活 —— 走 ActivateWindow(带线程响应探测),
    /// 且不触碰目标内部的焦点控件,因此不会造成 TSF 焦点脱节。
    /// </summary>
    private static async Task<bool> WaitAndActivateAsync(IntPtr target, int timeoutMilliseconds)
    {
        if (await WaitForForegroundAsync(target, 250)) return true;
        NativeMethods.ActivateWindow(target);
        return await WaitForForegroundAsync(target, timeoutMilliseconds);
    }

    private static async Task<bool> WaitForForegroundAsync(IntPtr target, int timeoutMilliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        DateTime? stableSince = null;
        while (DateTime.UtcNow < deadline)
        {
            if (NativeMethods.IsSameRootWindow(NativeMethods.GetForegroundWindow(), target))
            {
                stableSince ??= DateTime.UtcNow;
                if (DateTime.UtcNow - stableSince.Value >= TimeSpan.FromMilliseconds(150)) return true;
            }
            else
            {
                stableSince = null;
            }
            await Task.Delay(15);
        }
        return false;
    }

    /// <summary>
    /// 判断呼出前的焦点是否已经自然回到原处。回来了就不该再强设一次焦点:
    /// 跨进程 SetFocus 与 UIA SetFocus 都只改 Win32 焦点,不会让目标应用重走自己的获焦握手,
    /// TSF 焦点文档因此与 Win32 焦点脱节,输入法查不到插入符矩形,候选栏退化到屏幕左上角。
    /// 判断刻意保守:拿不准一律返回 false 退回强制回焦,不牺牲粘贴成功率。
    /// </summary>
    private static bool IsPasteFocusIntact(IntPtr target, IntPtr focus, AutomationElement? automationFocus, bool isChromium)
    {
        if (!NativeMethods.IsSameRootWindow(NativeMethods.GetForegroundWindow(), target)) return false;

        // Chromium/Electron:Win32 焦点停在渲染窗口上不代表 DOM 输入框已回焦,只能比对 UIA 焦点元素。
        if (isChromium)
        {
            if (automationFocus is null) return false;
            try
            {
                return Automation.Compare(AutomationElement.FocusedElement, automationFocus);
            }
            catch (Exception ex)
            {
                Log.Debug($"比对 UIA 焦点失败:{ex.Message}");
                return false;
            }
        }

        // 普通应用:焦点控件句柄必须与呼出时捕获的完全一致(同窗口内换了控件也按没回焦处理)。
        return focus != IntPtr.Zero && NativeMethods.GetFocusedControlOf(target) == focus;
    }

    /// <summary>
    /// 兜底回焦:仅在 <see cref="IsPasteFocusIntact"/> 判定焦点没能自然回来时调用。
    /// UIA SetFocus 只对 Chromium/Electron 的自绘输入框有必要(恢复顶层 Win32 焦点无法恢复 DOM 焦点);
    /// 普通 TSF 应用上它同样会打乱输入上下文,故降级为 Win32 回焦失败后的最后一招。
    /// </summary>
    private static bool TryRestorePasteFocus(
        IntPtr target,
        IntPtr focus,
        AutomationElement? automationFocus,
        bool isChromium)
    {
        // 关键区别(踩过坑,别改回去):
        //   - UIA SetFocus **会**让输入法候选栏飞到屏幕左上角 —— 不能用;
        //   - Win32 SetFocus(带 AttachThreadInput) **不会** —— 目标收到 WM_SETFOCUS
        //     后自己内部处理焦点,TSF 上下文由它自己重建。
        //
        // 之前为了规避输入法问题直接 'if (isChromium) return false' 短路,
        // 导致 Chromium 目标的焦点永远恢复不了(日志 focusRestored=False),
        // 粘贴必然失败。两者可以兼得,走 Win32 SetFocus 这条路即可。
        var focusTarget = focus;
        if (focusTarget == IntPtr.Zero || focusTarget == target)
        {
            // 呼出时没记到具体控件时退而求其次用渲染窗口:
            // Chromium 渲染窗口收到 WM_SETFOCUS 会把焦点下发到最近的 DOM 元素。
            var renderWidget = NativeMethods.FindRenderWidgetChild(target);
            if (renderWidget != IntPtr.Zero) focusTarget = renderWidget;
        }

        if (focusTarget != IntPtr.Zero && NativeMethods.SetFocusTo(focusTarget)) return true;

        // UIA SetFocus 只作为最后兜底,且仅对非 Chromium:对 Chromium 既无效又打乱 TSF。
        return !isChromium && TrySetAutomationFocus(target, automationFocus);
    }

    private static bool TrySetAutomationFocus(IntPtr target, AutomationElement? automationFocus)
    {
        if (automationFocus is null) return false;
        try
        {
            automationFocus.SetFocus();
            return NativeMethods.IsSameRootWindow(NativeMethods.GetForegroundWindow(), target);
        }
        catch (Exception ex)
        {
            Log.Debug($"恢复 UIA 焦点失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 按设置定位窗口(呼出时):center=屏幕中心(光标所在屏幕),cursor=跟随鼠标(光标右下方)。
    /// 定位在 Show 之前执行,避免旧位置闪现。
    /// </summary>
    private void PositionAtShow()
    {
        try
        {
            var work = GetCursorWorkArea();
            if (work is null) return;

            var wDips = Math.Max(App.Services.Settings.WindowWidth, MinWidthDips);
            var hDips = Math.Max(App.Services.Settings.WindowHeight, MinHeightDips);
            var widthPx = Math.Max(DipsToPx(wDips), DipsToPx(MinWidthDips));
            var heightPx = Math.Max(DipsToPx(hDips), DipsToPx(MinHeightDips));

            AppWindow.Resize(new SizeInt32(widthPx, heightPx));

            int x, y;
            if (App.Services.Settings.WindowPositionMode == "center")
            {
                x = work.Value.Left + (work.Value.Right - work.Value.Left - widthPx) / 2;
                y = work.Value.Top + (work.Value.Bottom - work.Value.Top - heightPx) / 2;
            }
            else
            {
                const int offset = 16;
                if (!NativeMethods.GetCursorPos(out var cursor))
                {
                    cursor = new NativeMethods.POINT { X = work.Value.Left + 100, Y = work.Value.Top + 100 };
                }
                x = cursor.X + offset;
                y = cursor.Y + offset;
                // 防止超出屏幕右下边缘(光标靠近角落时窗口整体回移)
                if (x + widthPx > work.Value.Right) x = work.Value.Right - widthPx;
                if (y + heightPx > work.Value.Bottom) y = work.Value.Bottom - heightPx;
                if (x < work.Value.Left) x = work.Value.Left;
                if (y < work.Value.Top) y = work.Value.Top;
            }
            AppWindow.Move(new PointInt32(x, y));
        }
        catch (Exception ex)
        {
            Log.Error("定位剪贴板窗口失败", ex);
        }
    }

    /// <summary>光标所在监视器的工作区(排除任务栏);失败回退主屏工作区。</summary>
    private NativeMethods.RECT? GetCursorWorkArea()
    {
        try
        {
            if (NativeMethods.GetCursorPos(out var cursor))
            {
                var hMon = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MonitorDefaultToNearest);
                if (hMon != IntPtr.Zero)
                {
                    var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                    if (NativeMethods.GetMonitorInfo(hMon, ref info)) return info.rcWork;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("获取光标所在屏幕失败", ex);
        }
        // 回退:主屏(GetSystemMetrics 不含工作区概念,直接用屏幕尺寸)
        int sw = NativeMethods.GetSystemMetrics(0 /* SM_CXSCREEN */);
        int sh = NativeMethods.GetSystemMetrics(1 /* SM_CYSCREEN */);
        return new NativeMethods.RECT { Left = 0, Top = 0, Right = sw, Bottom = sh };
    }

    /// <summary>顶栏作为拖拽区,搜索框与按钮区域标记为穿透(可点击/输入)。</summary>
    private void SetupDragRegions()
    {
        if (Content is not FrameworkElement root) return;
        var topBar = root.FindName("TopBar") as FrameworkElement;
        if (topBar is null) return;

        SetTitleBar(topBar);
        UpdatePassthrough(root);
        topBar.SizeChanged += (_, _) => UpdatePassthrough(root);
    }

    /// <summary>把顶栏内的交互控件(搜索框 + 按钮)区域设为点击穿透,拖拽区其余部分仍可拖动窗口。</summary>
    private void UpdatePassthrough(FrameworkElement root)
    {
        var scale = root.XamlRoot.RasterizationScale;
        var regions = new List<RectInt32>();
        foreach (var name in new[] { "TopButtons" })
        {
            if (root.FindName(name) is FrameworkElement el &&
                el.ActualWidth > 0 && el.ActualHeight > 0)
            {
                var transform = el.TransformToVisual(root);
                var point = transform.TransformPoint(new Point(0, 0));
                regions.Add(new RectInt32(
                    (int)(point.X * scale),
                    (int)(point.Y * scale),
                    (int)(el.ActualWidth * scale),
                    (int)(el.ActualHeight * scale)));
            }
        }
        if (regions.Count > 0)
        {
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(NonClientRegionKind.Passthrough, regions.ToArray());
        }
    }

    /// <summary>记忆当前窗口尺寸(隐藏/关闭前调用,含 DPI 换算回 dips 存储)。</summary>
    private void PersistWindowSize()
    {
        try
        {
            if (!AppWindow.IsVisible) return;
            var wDips = PxToDips(AppWindow.Size.Width);
            var hDips = PxToDips(AppWindow.Size.Height);
            if (wDips < MinWidthDips || hDips < MinHeightDips) return;

            var s = App.Services.Settings;
            s.WindowWidth = wDips;
            s.WindowHeight = hDips;
            s.Save();
        }
        catch (Exception ex)
        {
            Log.Warn("记忆窗口尺寸失败:" + ex.Message);
        }
    }

    private double PxToDips(int px)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        return dpi > 0 ? px * 96.0 / dpi : px;
    }

    private int DipsToPx(double dips)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        return (int)Math.Round(dips * dpi / 96.0);
    }
}
