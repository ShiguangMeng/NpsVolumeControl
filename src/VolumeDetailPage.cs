using System.Runtime.InteropServices;
using NpsVolumeControl.Input;
using NpsVolumeControl.Native;
using NpsVolumeControl.Probes;
using NpsVolumeControl.Render;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsVolumeControl;

/// <summary>
/// 详情页 = 音量面板 + 音量合成器。展开后整块替换岛体内容：
///   主音量卡（大图标 + 百分比 + 静音 + 拖动滑块）
///   → 应用音量列表（视口固定显示 3 行，可滚动条 / 滚轮滚动；每行图标 + 名称 + 进度条 + 百分比）
///   → 底部出口按钮。
///
/// ★ 滚轮的分工（钩子在 <see cref="Input.WheelHook"/>）★
/// 悬浮在某条进度条上滚动 = 调对应音量（主滑块调主音量、应用进度条调那个应用）；
/// 悬浮在详情页其它区域滚动 = 滚动应用列表。实现：绘制时把各进度条的**岛内逻辑矩形**
/// 上报给钩子（<see cref="ReportWheelTargets"/>），钩子按矩形路由；
/// 非进度条区域的档数经 <see cref="VolumeState.TakeScrollRows"/> 回流到本页滚动。
///
/// ★ 尺寸恒定 ★
/// 详情页尺寸参与宿主窗口尺寸计算，按内容变高会让岛体每帧抖动；这里所有卡片位置都是常量。
///
/// ★ 两条交互通道的分工（宿主左键按下会**同时**触发两条通道）★
///   · 滑块 / 滚动条（按住拖动）→ 只走鼠标事件 OnMouseDown / OnMouseMove / OnMouseUp；
///     它们在 HitTest 里返回 None，所以不会同时触发动作回调。
///   · 按钮 / 行首静音点按（单击）→ 只走 HitTest / OnAction；鼠标事件里对这些区域不做任何处理。
/// </summary>
internal sealed class VolumeDetailPage : IDetailPage
{
    private const float PageWidth = 384f;
    private const float PageHeight = 270f;

    private const float Margin = 14f;
    private const float CardRadius = 10f;
    private const float TitleSize = 13.5f;
    private const float FontSize = 12.5f;
    private const float SmallSize = 11f;

    private const float HeaderY = 8f;
    private const float MasterCardY = 26f;
    private const float MasterCardH = 64f;
    private const float SessionTitleY = 100f;
    private const float ViewportY = 116f;
    private const float RowHeight = 36f;
    private const int ViewportRows = 3;
    private const float ViewportHeight = RowHeight * ViewportRows;
    private const float FooterY = 232f;

    // 应用行内的横向布局（局部坐标）
    private const float RowIconX = 16f;
    private const float RowIconSize = 16f;
    private const float RowNameX = 40f;
    private const float RowNameWidth = 84f;
    private const float RowTrackX = 128f;
    private const float RowTrackWidth = 148f;
    private const float RowPercentRight = 356f;

    private const string ActionMute = "mute";
    private const string ActionRefresh = "refresh";
    private const string ActionClose = "close";
    private const string ActionSessionMutePrefix = "ssmute:";

    private readonly VolumeState _state;

    private bool _draggingMaster;
    private bool _hoverMaster;
    private string? _draggingSessionKey;
    private string? _hoverSessionKey;
    private bool _draggingScrollbar;

    /// <summary>应用列表的滚动位置（行单位，0 ~ 行数-ViewportRows）。</summary>
    private float _scrollFirst;

    public VolumeDetailPage(VolumeState state) => _state = state;

    /// <summary>
    /// 鼠标离开后 4 秒才自动收起：面板里有要拖动的滑块，宿主内置的 ~900ms 会在用户
    /// 把鼠标挪出去的一瞬间把面板收掉。4 秒仍在宿主允许区间（0.5~60 秒）内。
    /// </summary>
    public TimeSpan AutoCollapseDelay => TimeSpan.FromSeconds(4);

    public float MeasureWidth() => PageWidth;

    public float MeasureHeight() => PageHeight;

    // ── 绘制 ─────────────────────────────────────────────────────────────

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        // 宿主给的 rect 是**岛内绝对坐标**（Left 可非 0），而 HitTest / OnMouse* 收到的是
        // **相对详情页左上角**的坐标。内部一律按局部坐标布局，绘制时整体平移一次。
        try
        {
            _state.DetailPageStamp = Environment.TickCount64;

            canvas.Save();
            canvas.Translate(rect.Left, rect.Top);
            DrawLocal(canvas, frame);
            canvas.Restore();

            ReportWheelTargets(rect);
        }
        catch (Exception ex)
        {
            try { canvas.Restore(); } catch { }
            _state.NoteDrawFailure("详情页绘制失败", ex);
        }
    }

    private void DrawLocal(SKCanvas canvas, WidgetFrame frame)
    {
        var theme = frame.Theme;
        byte alpha = frame.Alpha;

        // 字体面是向宿主借的进程级共享资源，**绝不能释放**
        var typeface = PluginFont.Resolve();
        // 各块文字按自己身后的底色取色（标题在左上一、主音量在中部、说明在中上）；
        // 取色点交给宿主逐元素网格（PluginTone），三种材质同一套口径
        var titleRect = new SKRect(Margin, HeaderY, PageWidth - Margin, HeaderY + TitleSize + 6f);
        var masterRect = SKRect.Create(Margin, MasterCardY, PageWidth - Margin * 2, MasterCardH);
        var sessionHeaderRect = new SKRect(Margin, SessionTitleY, PageWidth - Margin, SessionTitleY + SmallSize + 6f);
        using var titlePaint = PaintKit.Text(typeface, TitleSize,
            PluginTone.ColorFor(canvas, titleRect, theme.TextColor).WithAlpha(alpha));
        using var textPaint = PaintKit.Text(typeface, FontSize,
            PluginTone.ColorFor(canvas, masterRect, theme.TextColor).WithAlpha(alpha));
        using var smallPaint = PaintKit.Text(typeface, SmallSize,
            PluginTone.ColorFor(canvas, sessionHeaderRect, theme.SubTextColor, sub: true).WithAlpha(alpha));
        using var cardPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.10f)),
        };

        // 滚轮钩子线程攒下的滚动档（每格一行），绘制前应用
        ApplyPendingScroll();

        // ── 标题行 ──
        PluginTone.DrawText(canvas, theme, "音量", Margin, HeaderY + TitleSize, titlePaint);
        var snapshot = _state.Volume;
        string status = snapshot.Available ? (snapshot.Muted ? "已静音" : $"主音量 {snapshot.Percent}%") : "无音频设备";
        using (var right = PaintKit.Derivative(smallPaint, align: SKTextAlign.Right))
        {
            PluginTone.DrawText(canvas, theme, status, PageWidth - Margin, HeaderY + TitleSize, right, sub: true);
        }

        // ── 主音量卡 ──
        canvas.DrawRoundRect(SKRect.Create(Margin, MasterCardY, PageWidth - Margin * 2, MasterCardH),
            CardRadius, CardRadius, cardPaint);
        DrawMasterCard(canvas, frame, smallPaint);

        // ── 应用音量列表 ──
        var sessions = _state.AudioSessions.Sessions;
        using (var header = PaintKit.Derivative(smallPaint))
        {
            PluginTone.DrawText(canvas, theme, "应用音量", Margin, SessionTitleY + SmallSize, header, sub: true);
            string hint = _state.AudioSessions.Available
                ? (sessions.Length > 0 ? $"{sessions.Length} 个 · 悬浮进度条滚轮可调" : "没有应用在发声")
                : "会话不可用";
            using var hintRight = PaintKit.Derivative(smallPaint, align: SKTextAlign.Right);
            PluginTone.DrawText(canvas, theme, hint, PageWidth - Margin, SessionTitleY + SmallSize, hintRight, sub: true);
        }

        float maxScroll = Math.Max(0f, sessions.Length - ViewportRows);
        _scrollFirst = Math.Clamp(_scrollFirst, 0f, maxScroll);

        int first = (int)Math.Floor(_scrollFirst);
        canvas.Save();
        canvas.ClipRect(SKRect.Create(0f, ViewportY - 2f, PageWidth, ViewportHeight + 4f));
        for (int v = 0; v < ViewportRows; v++)
        {
            int index = first + v;
            if (index >= sessions.Length) break;
            // 首行跟随滚动的小数部分上移，滚动才平滑
            float rowY = ViewportY + v * RowHeight - (_scrollFirst - first) * RowHeight;
            DrawSessionRow(canvas, sessions[index], rowY, frame, smallPaint, textPaint);
        }
        canvas.Restore();

        DrawScrollbar(canvas, maxScroll, theme, alpha);

        // ── 底部两个出口 ──
        DrawButton(canvas, FooterButtonRect(0), "立即刷新", theme, alpha);
        DrawButton(canvas, FooterButtonRect(1), "收起", theme, alpha);
    }

    private void DrawMasterCard(SKCanvas canvas, WidgetFrame frame, SKPaint smallPaint)
    {
        var snapshot = _state.Volume;
        var theme = frame.Theme;
        byte alpha = frame.Alpha;

        // 大喇叭 + 大号百分比
        var glyphBox = SKRect.Create(Margin + 14f, MasterCardY + 8f, 20f, 20f);
        Glyphs.DrawSpeaker(canvas, glyphBox, snapshot.Scalar, snapshot.Muted,
            PluginTone.ColorFor(canvas, glyphBox, theme.TextColor), alpha);

        using (var big = PaintKit.Derivative(smallPaint, size: 15f))
        {
            string percent = snapshot.Available ? (snapshot.Muted ? "静音" : $"{snapshot.Percent}%") : "—";
            PluginTone.DrawText(canvas, theme, percent, glyphBox.Right + 10f, MasterCardY + 23f, big);
        }

        // 静音按钮（卡片右上角）
        DrawButton(canvas, MuteButtonRect(), snapshot.Muted ? "取消静音" : "静音", theme, alpha);

        // 滑块轨道
        var track = MasterTrackRect();
        using (var trackPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.28f)),
        })
        {
            canvas.DrawRoundRect(track, track.Height * 0.5f, track.Height * 0.5f, trackPaint);
        }

        float ratio = snapshot.Available ? Math.Clamp(snapshot.Scalar, 0f, 1f) : 0f;
        DrawTrackFill(canvas, track, ratio, theme, alpha, _hoverMaster || _draggingMaster);

        if (!snapshot.Available)
        {
            using var note = PaintKit.Derivative(smallPaint);
            PluginTone.DrawText(canvas, theme, "未检测到默认输出设备，滑块不可用",
                track.Left, track.Bottom + 16f, note, sub: true);
        }
    }

    private void DrawSessionRow(SKCanvas canvas, AudioSessionInfo session, float rowY,
        WidgetFrame frame, SKPaint smallPaint, SKPaint textPaint)
    {
        var theme = frame.Theme;
        byte alpha = frame.Alpha;
        bool hovered = _hoverSessionKey == session.Key || _draggingSessionKey == session.Key;

        // 行底（悬浮提示可交互）
        if (hovered)
        {
            using var rowBg = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.08f)),
            };
            canvas.DrawRoundRect(SKRect.Create(Margin, rowY + 2f, PageWidth - Margin * 2, RowHeight - 4f),
                7f, 7f, rowBg);
        }

        byte contentAlpha = (byte)(alpha * (session.Muted ? 0.55f : 1f));

        // 图标
        var iconBox = SKRect.Create(RowIconX, rowY + (RowHeight - RowIconSize) * 0.5f, RowIconSize, RowIconSize);
        if (session.Icon != null)
        {
            using var iconPaint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(session.Icon, iconBox, iconPaint);
        }
        else
        {
            using var placeholder = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.22f)),
            };
            canvas.DrawRoundRect(iconBox, 4f, 4f, placeholder);
        }

        // 名称（固定宽度内截断）：按这一行自己的底色取色
        var rowRect = new SKRect(Margin, rowY + 2f, PageWidth - Margin, rowY + RowHeight - 2f);
        var namePaint = PaintKit.Text(PluginFont.Resolve(), SmallSize,
            PluginTone.ColorFor(canvas, rowRect, theme.TextColor).WithAlpha(contentAlpha));
        using (namePaint)
        {
            PluginTone.DrawText(canvas, theme, Truncate(session.Name, namePaint, RowNameWidth), RowNameX,
                PaintKit.Baseline(namePaint, rowY + RowHeight * 0.5f), namePaint);
        }

        // 进度条
        var track = SessionTrackRect(rowY);
        using (var trackPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.28f)),
        })
        {
            canvas.DrawRoundRect(track, track.Height * 0.5f, track.Height * 0.5f, trackPaint);
        }
        DrawTrackFill(canvas, track, Math.Clamp(session.Volume, 0f, 1f), theme, contentAlpha, hovered);

        // 百分比
        using (var percent = PaintKit.Derivative(smallPaint,
                   theme.SubTextColor.WithAlpha(contentAlpha), SKTextAlign.Right))
        {
            PluginTone.DrawText(canvas, theme, $"{Math.Round(session.Volume * 100f)}%", RowPercentRight,
                PaintKit.Baseline(percent, rowY + RowHeight * 0.5f), percent, sub: true);
        }
    }

    private void DrawTrackFill(SKCanvas canvas, SKRect track, float ratio,
        RenderTheme theme, byte alpha, bool emphasized)
    {
        float filled = track.Width * ratio;
        if (filled <= 1f) return;

        using var filledPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.TextColor.WithAlpha((byte)(alpha * (emphasized ? 0.95f : 0.75f))),
        };
        canvas.DrawRoundRect(SKRect.Create(track.Left, track.Top, filled, track.Height),
            track.Height * 0.5f, track.Height * 0.5f, filledPaint);

        using var knobPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.TextColor.WithAlpha(alpha),
        };
        canvas.DrawCircle(track.Left + filled, track.MidY, 6f, knobPaint);
    }

    private void DrawScrollbar(SKCanvas canvas, float maxScroll, RenderTheme theme, byte alpha)
    {
        if (maxScroll <= 0f) return;

        float trackX = PageWidth - Margin - 5f;
        var trackRect = SKRect.Create(trackX, ViewportY, 4f, ViewportHeight);
        using var trackPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.18f)),
        };
        canvas.DrawRoundRect(trackRect, 2f, 2f, trackPaint);

        var (thumbH, thumbY) = ScrollThumbGeometry(maxScroll);
        using var thumbPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * (_draggingScrollbar ? 0.85f : 0.5f))),
        };
        canvas.DrawRoundRect(SKRect.Create(trackX, thumbY, 4f, thumbH), 2f, 2f, thumbPaint);
    }

    private void DrawButton(SKCanvas canvas, SKRect rect, string label, RenderTheme theme, byte alpha)
    {
        using var fill = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = theme.SubTextColor.WithAlpha((byte)(alpha * 0.18f)),
        };
        canvas.DrawRoundRect(rect, 7f, 7f, fill);

        // 字体面向宿主借用，绝不能释放（同 DrawLocal 的说明）
        var typeface = PluginFont.Resolve();
        using var text = PaintKit.Text(typeface, SmallSize,
            PluginTone.ColorFor(canvas, rect, theme.TextColor).WithAlpha(alpha), SKTextAlign.Center);
        PluginTone.DrawText(canvas, theme, label, rect.MidX, PaintKit.Baseline(text, rect.MidY), text);
    }

    /// <summary>固定像素宽度内截断文字（超长加省略号）。名称过长时保住右侧的进度条与百分比。</summary>
    private static string Truncate(string text, SKPaint paint, float maxWidth)
    {
        if (paint.MeasureText(text) <= maxWidth) return text;
        while (text.Length > 1 && paint.MeasureText(text + "…") > maxWidth) text = text[..^1];
        return text + "…";
    }

    // ── 滚动 ─────────────────────────────────────────────────────────────

    private void ApplyPendingScroll()
    {
        int rows = _state.TakeScrollRows();
        if (rows == 0) return;

        // rows 正数 = 滚轮向前推（delta +120）= 内容向上回滚，与系统滚动方向一致：
        // 向前滚应看到列表里更靠前的行，所以这里做减法。
        _scrollFirst -= rows;
    }

    // ── 滚轮目标上报（渲染线程每帧；钩子线程只读快照） ───────────────────

    /// <summary>
    /// 把主滑块与可见会话进度条按**岛内逻辑坐标**上报给滚轮钩子。
    /// 屏幕坐标由钩子在命中当下用同一帧的换算快照算（换算与收起态组件共用 <see cref="WheelScreenMap"/>）。
    /// 详情页收起后本方法不再被调用，目标表过期，钩子自动退回收起态行为。
    /// </summary>
    private void ReportWheelTargets(SKRect rect)
    {
        try
        {
            if (!WheelScreenMap.TryGetMap(_state.Wheel.IslandWindow, out var map))
            {
                _state.Wheel.UpdateTargets(null);
                return;
            }

            // 宿主给的 rect 是岛内绝对坐标，加在本页局部矩形上即得岛内逻辑矩形
            SKRect Local(SKRect local) => SKRect.Create(
                rect.Left + local.Left, rect.Top + local.Top, local.Width, local.Height);

            var sessions = _state.AudioSessions.Sessions;
            int first = (int)Math.Floor(_scrollFirst);
            var entries = new List<WheelTarget>(1 + ViewportRows)
            {
                new() { Rect = Local(MasterTrackHitRect()), IsMaster = true },
            };
            for (int v = 0; v < ViewportRows; v++)
            {
                int index = first + v;
                if (index >= sessions.Length) break;
                entries.Add(new WheelTarget
                {
                    Rect = Local(SessionTrackHitRect(v)),
                    Key = sessions[index].Key,
                });
            }

            _state.Wheel.UpdateScreenMap(map);
            _state.Wheel.UpdateTargets(new WheelTargets
            {
                Stamp = Environment.TickCount64,
                DetailRect = Local(SKRect.Create(0f, 0f, PageWidth, PageHeight)),
                Entries = entries.ToArray(),
            });
        }
        catch (Exception ex)
        {
            _state.Wheel.UpdateTargets(null);
            _state.NoteDrawFailure("滚轮目标上报失败", ex);
        }
    }

    // ── 命中与动作 ───────────────────────────────────────────────────────

    public WidgetHit HitTest(float x, float y, SKRect rect)
    {
        if (MuteButtonRect().Contains(x, y)) return new WidgetHit(ActionMute);
        if (FooterButtonRect(0).Contains(x, y)) return new WidgetHit(ActionRefresh);
        if (FooterButtonRect(1).Contains(x, y)) return new WidgetHit(ActionClose);

        // 行首图标 + 名称区：点按切换该应用的静音
        var sessions = _state.AudioSessions.Sessions;
        int first = (int)Math.Floor(_scrollFirst);
        for (int v = 0; v < ViewportRows; v++)
        {
            int index = first + v;
            if (index >= sessions.Length) break;
            float rowY = ViewportY + v * RowHeight;
            if (SessionMuteHitRect(rowY).Contains(x, y))
                return new WidgetHit(ActionSessionMutePrefix + sessions[index].Key);
        }

        // 滑块与滚动条不在这里处理：它们走鼠标事件（见 OnMouseDown / OnMouseMove / OnMouseUp）
        return WidgetHit.None;
    }

    public void OnAction(string? action, float x, float y)
    {
        if (action == null) return;

        try
        {
            if (action == ActionMute) { _state.RequestToggleMute(); return; }
            if (action == ActionRefresh) { _state.RefreshAll(); _state.RefreshAudioSessions(); return; }
            if (action == ActionClose) { _state.Host.CloseDetailPage(); return; }
            if (action.StartsWith(ActionSessionMutePrefix, StringComparison.Ordinal))
            {
                string key = action[ActionSessionMutePrefix.Length..];
                var session = FindSession(key);
                if (session != null) _state.SetSessionMute(key, !session.Muted);
                return;
            }
        }
        catch (Exception ex) { _state.Log.Error("详情页动作处理失败", ex); }
    }

    private AudioSessionInfo? FindSession(string key)
    {
        foreach (var session in _state.AudioSessions.Sessions)
        {
            if (string.Equals(session.Key, key, StringComparison.Ordinal)) return session;
        }
        return null;
    }

    // ── 鼠标事件（滑块拖动 + 滚动条） ────────────────────────────────────

    public void OnMouseDown(float x, float y)
    {
        // 滚动条优先：拇指按下 = 拖动；槽内按下 = 翻页
        if (MaxScroll() > 0f)
        {
            var thumb = ScrollThumbRect();
            if (thumb.Contains(x, y))
            {
                _draggingScrollbar = true;
                return;
            }
            var slot = SKRect.Create(PageWidth - Margin - 9f, ViewportY, 12f, ViewportHeight);
            if (slot.Contains(x, y))
            {
                _scrollFirst += thumb.Top > y ? -ViewportRows : ViewportRows;
                return;
            }
        }

        if (_state.Volume.Available && MasterTrackHitRect().Contains(x, y))
        {
            _draggingMaster = true;
            ApplyMasterFromX(x);
            return;
        }

        var sessions = _state.AudioSessions.Sessions;
        int first = (int)Math.Floor(_scrollFirst);
        for (int v = 0; v < ViewportRows; v++)
        {
            int index = first + v;
            if (index >= sessions.Length) break;
            if (!SessionTrackHitRect(ViewportY + v * RowHeight).Contains(x, y)) continue;

            _draggingSessionKey = sessions[index].Key;
            ApplySessionFromX(sessions[index], x);
            return;
        }
    }

    public void OnMouseMove(float x, float y)
    {
        if (_draggingScrollbar)
        {
            // 拇指拖动：把光标 y 按槽几何反演成滚动位置
            float max = MaxScroll();
            if (max > 0f)
            {
                var (thumbH, _) = ScrollThumbGeometry(max);
                float span = ViewportHeight - thumbH;
                if (span > 1f)
                {
                    _scrollFirst = Math.Clamp((y - ViewportY - thumbH * 0.5f) / span * max, 0f, max);
                }
            }
            return;
        }

        _hoverMaster = MasterTrackHitRect().Contains(x, y);
        if (_draggingMaster) ApplyMasterFromX(x);

        _hoverSessionKey = null;
        if (_draggingSessionKey != null)
        {
            var session = FindSession(_draggingSessionKey);
            if (session != null) ApplySessionFromX(session, x);
        }
        else
        {
            var sessions = _state.AudioSessions.Sessions;
            int first = (int)Math.Floor(_scrollFirst);
            for (int v = 0; v < ViewportRows; v++)
            {
                int index = first + v;
                if (index >= sessions.Length) break;
                if (SessionTrackHitRect(ViewportY + v * RowHeight).Contains(x, y))
                {
                    _hoverSessionKey = sessions[index].Key;
                    break;
                }
            }
        }
    }

    public void OnMouseUp(float x, float y)
    {
        if (_draggingMaster) ApplyMasterFromX(x);
        if (_draggingSessionKey != null)
        {
            var session = FindSession(_draggingSessionKey);
            if (session != null) ApplySessionFromX(session, x);
        }
        _draggingMaster = false;
        _draggingSessionKey = null;
        _draggingScrollbar = false;
    }

    public void OnMouseLeave()
    {
        // 按下后拖出岛体再松手：抬起不会来，只能在这里复位，否则滑块会黏住鼠标
        _draggingMaster = false;
        _draggingSessionKey = null;
        _draggingScrollbar = false;
        _hoverMaster = false;
        _hoverSessionKey = null;
    }

    private float MaxScroll() => Math.Max(0f, _state.AudioSessions.Sessions.Length - ViewportRows);

    private void ApplyMasterFromX(float x)
    {
        var track = MasterTrackRect();
        float ratio = (x - track.Left) / Math.Max(1f, track.Width);
        _state.SetVolumeScalar(Math.Clamp(ratio, 0f, 1f));
    }

    private void ApplySessionFromX(AudioSessionInfo session, float x)
    {
        var track = SessionTrackRect(sessionRowY(session.Key));
        float ratio = (x - track.Left) / Math.Max(1f, track.Width);
        _state.SetSessionVolume(session.Key, Math.Clamp(ratio, 0f, 1f));
    }

    /// <summary>会话当前画在第几可见行（拖动中换算鼠标 x 用）；找不到返回 0。</summary>
    private float sessionRowY(string key)
    {
        int first = (int)Math.Floor(_scrollFirst);
        for (int v = 0; v < ViewportRows; v++)
        {
            int index = first + v;
            if (index < _state.AudioSessions.Sessions.Length &&
                string.Equals(_state.AudioSessions.Sessions[index].Key, key, StringComparison.Ordinal))
                return ViewportY + v * RowHeight;
        }
        return ViewportY;
    }

    // ── 布局矩形（渲染、命中、滚轮目标三者共用，避免多处各写一份而错位） ──

    private static SKRect MasterTrackRect()
        => SKRect.Create(Margin + 14f, MasterCardY + 42f, PageWidth - Margin * 2 - 28f, 10f);

    /// <summary>滑块的命中高度放大：10px 的细轨道直接点很难点中。</summary>
    private static SKRect MasterTrackHitRect() => SKRect.Inflate(MasterTrackRect(), 0f, 10f);

    private static SKRect MuteButtonRect()
        => SKRect.Create(PageWidth - Margin - 14f - 72f, MasterCardY + 8f, 72f, 24f);

    /// <summary>可见行号 v（0 / 1）的进度条矩形。<paramref name="rowY"/> = 行顶部的局部 y。</summary>
    private static SKRect SessionTrackRect(float rowY)
        => SKRect.Create(RowTrackX, rowY + (RowHeight - 8f) * 0.5f, RowTrackWidth, 8f);

    private static SKRect SessionTrackHitRect(float rowY) => SKRect.Inflate(SessionTrackRect(rowY), 0f, 9f);

    /// <summary>行首「图标 + 名称」的静音点按命中区。</summary>
    private static SKRect SessionMuteHitRect(float rowY)
        => SKRect.Create(Margin, rowY + 3f, RowTrackX - Margin - 6f, RowHeight - 6f);

    /// <summary>底部两等分按钮：0 立即刷新 / 1 收起。</summary>
    private static SKRect FooterButtonRect(int index)
    {
        const float gap = 6f;
        float width = (PageWidth - Margin * 2 - gap) / 2f;
        return SKRect.Create(Margin + index * (width + gap), FooterY, width, 26f);
    }

    /// <summary>滚动条拇指几何（绘制与命中共用同一套算式）。</summary>
    private (float Height, float Top) ScrollThumbGeometry(float max)
    {
        float thumbH = Math.Max(18f, ViewportHeight * (ViewportRows / (max + ViewportRows)));
        float span = ViewportHeight - thumbH;
        float thumbY = ViewportY + (max > 0f ? _scrollFirst / max * span : 0f);
        return (thumbH, thumbY);
    }

    private SKRect ScrollThumbRect()
    {
        float max = MaxScroll();
        if (max <= 0f) return SKRect.Empty;

        var (thumbH, thumbY) = ScrollThumbGeometry(max);
        return SKRect.Create(PageWidth - Margin - 9f, thumbY, 12f, thumbH);
    }
}
