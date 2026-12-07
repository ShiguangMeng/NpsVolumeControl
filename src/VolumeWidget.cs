using NpsVolumeControl.Input;
using NpsVolumeControl.Probes;
using NpsVolumeControl.Render;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsVolumeControl;

/// <summary>
/// 灵动岛组件：主音量。平时只画喇叭图标；**鼠标悬浮时才在图标右侧显示百分比**。
///
/// 交互：
///   · 左键单击 → 切换静音（组件上唯一的点击动作）；
///   · **滚轮 → 调主音量**。滚轮不是从宿主来的 —— 契约不转发滚轮消息，
///     由插件自己的低层鼠标钩子接管（见 <see cref="Input.WheelHook"/>），
///     因此这里看不到任何滚轮回调，组件只负责把当前值画出来；
///   · 右键 → 展开详情页（宿主默认行为）。
///
/// ★ 动态宽度 + 展开触发区 ★
/// 宿主虽按注册表版本缓存宽度，但插件可调 <c>IPluginHost.InvalidateWidgetLayout()</c>
/// 请求重测 —— 宽度是插件自己管理的。悬浮态翻转的那一帧调一次（不每帧调），
/// <see cref="MeasureWidth"/> 按当前悬浮态返回：平时只有图标（17px），
/// 悬浮时图标 + 百分比（61.5px），岛体宽度由宿主平滑过渡。
///
/// ⚠️ 宿主的点击判定先看**组件槽矩形**（宽 = <see cref="MeasureWidth"/>）再调 <see cref="HitTest"/>，
/// 槽外的一切点击根本进不到插件：左键没反应，右键会一路落到宿主、打开设置面板。
/// 而槽只有 17px 宽时，光标停在图标右侧的百分比区并不算悬浮 —— 于是「看着那里有点什么、点下去却没反应」。
/// 因此这里不用宿主给的 <c>frame.IsHovered</c> 单独判悬浮，而是叠加一层自带判定
/// （<see cref="ResolveHovered"/>）：光标只要落在**展开后组件将占到的整块矩形**内就展开，
/// 让「可悬停区」与「展开后的可点击区」完全重合。
/// </summary>
internal sealed class VolumeWidget : IAutoWidthWidget
{
    private const float SidePadding = 2f;
    private const float GlyphSize = 13f;
    private const float GlyphTextGap = 2.5f;
    private const float TextWidth = 42f;
    private const float FontSize = 15f;

    private const string ActionMute = "mute";

    private readonly VolumeState _state;
    private readonly VolumeDetailPage _detailPage;

    public VolumeWidget(VolumeState state)
    {
        _state = state;
        _detailPage = new VolumeDetailPage(state);
    }

    public string Id => "com.nps.volumecontrol.widget";

    public string DisplayName => "音量";

    public IDetailPage? DetailPage => _detailPage;

    /// <summary>最近一帧的悬浮态（渲染线程写读）。宽度切换与文字显隐的唯一依据。</summary>
    private volatile bool _hovered;

    /// <summary>未悬浮时的宽度：只有图标。</summary>
    private const float IdleWidth = SidePadding * 2 + GlyphSize;

    /// <summary>悬浮时的宽度：图标 + 间隔 + 百分比。</summary>
    private const float HoverWidth = SidePadding * 2 + GlyphSize + GlyphTextGap + TextWidth;

    /// <summary>展开比平时多占的宽度。岛体居中布局，展开时左右各让出它的一半。</summary>
    private const float HoverGrow = HoverWidth - IdleWidth;

    /// <summary>收起态槽宽（宿主在内容宽两侧各加 <see cref="WidgetKit.AutoPadX"/>）。</summary>
    private const float IdleSlotWidth = IdleWidth + WidgetKit.AutoPadX * 2f;

    /// <summary>展开态槽宽。</summary>
    private const float HoverSlotWidth = HoverWidth + WidgetKit.AutoPadX * 2f;

    /// <summary>
    /// 收起态槽的左边界，悬浮判定区的唯一锚点。只在**槽确实处于收起宽度**时更新。
    ///
    /// ⚠️ 判定区不能由「当前悬浮态」或「当前槽矩形」推导：宽度变化要等宿主重测 + 弹簧动画，
    /// 期间矩形还是旧值，一旦判定区跟着状态切换，就会形成
    /// 「展开 → 判定区收回当前矩形 → 光标落到区外 → 收起 → 判定区又扩开」的**逐帧自激频闪**。
    /// 锚点 + 常量推出的区间在两种状态下是同一个物理区间，因而是稳定的。
    /// </summary>
    private float _anchorLeft;
    private bool _anchorValid;

    /// <summary>上次请求「补宽」的时间，用于限频（每帧请求会让宿主的收窄迟滞永远不到期）。</summary>
    private long _lastGrowRequest;

    /// <summary>
    /// AutoWidth 协议：悬浮时「图标 + 间隔 + 百分比」，平时只有图标。
    /// 宽度随悬浮态变化，因此 <see cref="WidthVaries"/> 为 true；翻转时由
    /// <see cref="Draw"/> 调 <c>InvalidateWidgetLayout</c> 触发重测。
    /// </summary>
    public Box? Layout(float availableHeight)
    {
        var parts = new List<Box>(5)
        {
            WidgetKit.Gap(SidePadding),
            WidgetKit.Icon(GlyphSize),
        };
        if (_hovered)
        {
            parts.Add(WidgetKit.Gap(GlyphTextGap));
            parts.Add(WidgetKit.Icon(TextWidth));
        }
        parts.Add(WidgetKit.Gap(SidePadding));
        return WidgetKit.Row(parts.ToArray());
    }

    /// <summary>宽度随悬浮态变化：变宽立即生效、变窄有 600ms 确认，正好吸收悬浮抖动。</summary>
    public bool WidthVaries => true;

    /// <summary>老协议兜底：宿主只在 <see cref="Layout"/> 抛异常时才会问到它，与 AutoWidth 同口径。</summary>
    public float MeasureWidth(float availableHeight) => WidgetKit.Measure(Layout(availableHeight));

    // ── 绘制 ─────────────────────────────────────────────────────────────

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        if (rect.Width <= 1f || rect.Height <= 1f) return;

        // 换算快照每帧取一次：悬浮判定与滚轮矩形上报共用同一份，避免一帧两次系统调用。
        bool haveMap = WheelScreenMap.TryGetMap(_state.Wheel.IslandWindow, out var map);

        // 悬浮态翻转的那一帧请求宿主重测宽度（只在翻转时调一次，不每帧调）。
        // 先更新记录再请求：宿主下一帧重测时 Layout/MeasureWidth 才会返回新值。
        bool hovered = ResolveHovered(rect, frame, haveMap, map);
        if (hovered != _hovered)
        {
            _hovered = hovered;
            _state.Log.Add(hovered ? "音量组件展开（图标 + 百分比）" : "音量组件收起（只有图标）");
            RequestLayout();
        }
        else if (hovered && rect.Width < HoverSlotWidth - 1.5f)
        {
            // 已判悬浮但槽还是窄的（宿主迟滞把宽度收回去了 / 重测被合并）：补一次。
            // 只补「该宽没宽」；「该窄没窄」交给宿主 600ms 迟滞，反复请求会让它永远不到期。
            RequestLayout();
        }

        // 上报本组件的岛内矩形给滚轮钩子：收起态只在悬浮于本组件 UI 上时才接管滚轮，
        // 岛上其它任何位置（时钟、媒体、其它插件）都不碰。
        ReportCollapseRect(rect, haveMap, map);

        // 宿主给的 rect 是**岛内绝对坐标**（Left 可非 0），而 HitTest / OnLeftClick 收到的是
        // **相对 rect 的坐标**。两者必须换算到同一套数字上，否则画面错位、点了没反应。
        // 做法：内部一律按「局部坐标（原点 = rect 左上角）」布局与命中，绘制时整体平移一次。
        try
        {
            // 槽位左右各有 AutoPadX 留白：绘制以内容区为基准，与 Layout 的盒子同一份口径。
            var content = WidgetKit.ContentRect(rect);
            canvas.Save();
            canvas.Translate(content.Left, content.Top);
            DrawLocal(canvas, content.Width, content.Height, frame);
            canvas.Restore();
        }
        catch (Exception ex)
        {
            try { canvas.Restore(); } catch { }
            _state.NoteDrawFailure("音量组件绘制失败", ex);
        }
    }

    private void DrawLocal(SKCanvas canvas, float width, float height, WidgetFrame frame)
    {
        byte alpha = frame.Alpha;
        var theme = frame.Theme;
        float centerY = height * 0.5f + frame.TextOffsetY;

        // 悬停时给一层淡底：提示这里可以点、也可以滚（底宽 = 宿主本帧布局给的实际宽度）
        if (_hovered)
        {
            using var hover = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.16f)),
            };
            canvas.DrawRoundRect(SKRect.Create(0f, centerY - height * 0.34f, width, height * 0.68f),
                6f, 6f, hover);
        }

        var snapshot = _state.Volume;

        // 图标与百分比各自按身后的底色取色：玻璃材质下两者可能压在不同亮度的背景上。
        // 取色点交给宿主逐元素网格（PluginTone），实体 / 亚克力 / 液态玻璃同一套口径。
        var glyphBox = SKRect.Create(SidePadding, centerY - GlyphSize * 0.5f, GlyphSize, GlyphSize);
        var iconInk = PluginTone.ColorFor(canvas, glyphBox, theme.TextColor);

        // 字体每帧现取，且**绝不能释放**：宿主进程级共享资源，释放后全岛文字变乱码、宿主闪退。
        var typeface = PluginFont.Resolve();
        using var textPaint = PaintKit.Text(typeface, FontSize, theme.TextColor.WithAlpha(alpha));

        // 图标位置固定在组件左内边距处（组件内部不随悬浮移动）；文字只在悬浮时出现
        Glyphs.DrawSpeaker(canvas, glyphBox, snapshot.Scalar, snapshot.Muted, iconInk, alpha);

        if (!_hovered) return;

        string text = !snapshot.Available ? "—" : snapshot.Muted ? "静音" : $"{snapshot.Percent}%";
        float textLeft = glyphBox.Right + GlyphTextGap;
        float baseline = PaintKit.Baseline(textPaint, centerY);

        if (!snapshot.Available || snapshot.Muted)
        {
            using var faded = PaintKit.Derivative(textPaint, theme.SubTextColor.WithAlpha(alpha));
            PluginTone.DrawText(canvas, theme, text, textLeft, baseline, faded, sub: true);
        }
        else
        {
            PluginTone.DrawText(canvas, theme, text, textLeft, baseline, textPaint);
        }
    }

    /// <summary>
    /// 悬浮判定：宿主给的 <c>frame.IsHovered</c> 只在光标落进**当前组件槽**时为真，
    /// 而收起态槽只有 19px（图标），光标停在图标右侧的百分比区不算悬浮 —— 那里的点击会整片落空
    /// （左键没反应，右键会落到宿主、打开设置面板）。
    ///
    /// 因此这里叠加一层判定：光标落在**展开后组件将占到的那块槽位区间**内即算悬浮，
    /// 让「可悬停区」与「展开后的可点击区」完全重合。
    ///
    /// 区间由**收起态槽左边界**（<see cref="_anchorLeft"/>）+ 两个常量推出，与当前悬浮态无关，
    /// 所以不会自激（详见 <see cref="_anchorLeft"/> 的注释）。
    /// </summary>
    private bool ResolveHovered(SKRect rect, WidgetFrame frame, bool haveMap, IslandScreenMap map)
    {
        // 只有真正收到收起宽度时才重新锚定：宽度变化有宿主重测 + 弹簧动画的延迟，
        // 此时矩形会短暂停在中间值，不能拿来当锚点。
        if (!SlotLooksExpanded(rect.Width))
        {
            _anchorLeft = rect.Left;
            _anchorValid = true;
        }

        if (frame.IsHovered) return true;                       // 已在组件槽内：宿主说了算
        if (!haveMap) return false;
        if (!_state.Wheel.TryGetCursorScreen(out int screenX, out int screenY)) return false;

        // 锚点缺失（首帧就处于展开态）时退回当前矩形，避免整块判定区飞出去
        float anchor = _anchorValid ? _anchorLeft : rect.Left;
        return InHoverZone(anchor, rect, map.ToLogicalX(screenX), map.ToLogicalY(screenY));
    }

    /// <summary>槽宽更接近展开态还是收起态（宿主只会给出这两个宽度的取整值）。</summary>
    internal static bool SlotLooksExpanded(float slotWidth)
        => slotWidth > (IdleSlotWidth + HoverSlotWidth) * 0.5f;

    /// <summary>
    /// 光标是否落在悬浮判定区内：以**收起态槽左边界**为锚点、宽 = 展开态槽宽的那段区间。
    /// 区间与当前状态无关，因此不会自激。internal 供自检逐帧模拟。
    /// </summary>
    internal static bool InHoverZone(float anchorLeft, SKRect slot, float cursorX, float cursorY)
    {
        float zoneLeft = anchorLeft - HoverGrow * 0.5f;
        float zoneRight = zoneLeft + HoverSlotWidth;
        return cursorX >= zoneLeft && cursorX <= zoneRight && cursorY >= slot.Top && cursorY <= slot.Bottom;
    }

    /// <summary>
    /// 请求宿主重测本行宽度。限频 200ms：宿主对「变窄」有 600ms 确认期，
    /// 每帧请求会不断重置那个计时，宽度就永远收不回去。
    /// </summary>
    private void RequestLayout()
    {
        long now = Environment.TickCount64;
        if (now - _lastGrowRequest < 200) return;
        _lastGrowRequest = now;

        try { _state.Host.InvalidateWidgetLayout(); }
        catch (Exception ex) { _state.Log.Error("请求宽度重测失败", ex); }
    }

    /// <summary>
    /// 把本组件的岛内矩形上报滚轮钩子（收起态接管范围的唯一依据）。矩形本身存逻辑坐标，
    /// 屏幕坐标由钩子在命中当下用同一帧的换算快照算 —— 岛体移动 / 换 DPI 时缓存不会整体错位。
    /// 换算失败（岛体窗口不存在）时清空上报，钩子收起态不接管任何滚轮。
    /// </summary>
    private void ReportCollapseRect(SKRect rect, bool haveMap, IslandScreenMap map)
    {
        try
        {
            if (!haveMap)
            {
                _state.Wheel.UpdateCollapseRect(null);
                return;
            }

            _state.Wheel.UpdateScreenMap(map);
            _state.Wheel.UpdateCollapseRect(rect);
        }
        catch (Exception ex)
        {
            _state.Wheel.UpdateCollapseRect(null);
            _state.NoteDrawFailure("滚轮接管矩形上报失败", ex);
        }
    }

    // ── 命中与交互 ───────────────────────────────────────────────────────

    /// <summary>
    /// 命中整块组件。宿主传入的 x/y 是**相对本组件左上角**的坐标
    /// （与 <see cref="Draw"/> 收到的绝对 rect 不是一套），因此直接和组件尺寸比对。
    /// </summary>
    public WidgetHit HitTest(float x, float y, SKRect rect)
        => x >= 0 && x <= rect.Width && y >= 0 && y <= rect.Height
            ? new WidgetHit(ActionMute)
            : WidgetHit.None;

    public void OnLeftClick(string? action, float x, float y)
    {
        if (action != ActionMute) return;

        // 诊断行：区分「左键静音」与「右键展开」两条链路。用户侧出现过
        // 「右键却静音」的现象 —— 宿主右键链路不经过这里，若日志出现本行而用户
        // 确认按的是右键，即为鼠标驱动把右键发成了左键（部分触摸板 / 映射软件如此）。
        _state.Log.Key($"左键（{x:F0},{y:F0}）→ 快速静音");

        // 不在这里同步调 Core Audio：那是宿主消息线程，端点休眠时会把整个界面堵住，
        // 表现成「点下去没反应、再点一下才动」。
        try { _state.RequestToggleMute(); }
        catch (Exception ex) { _state.Log.Error("音量组件点击处理失败", ex); }
    }

    /// <summary>
    /// 右键不自行处理：本组件 <see cref="DetailPage"/> 非空，宿主会展开详情页并消费掉这次右键。
    /// </summary>
    public void OnRightClick() => _state.Log.Key("右键 → 交宿主展开详情页");

    public void OnActivate(IPluginHost host) { }

    public void OnDeactivate() { }
}
