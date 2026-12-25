#nullable enable

using System;
using System.Drawing;
using Tokra.Models;

namespace Tokra.UI.Win32;

/// <summary>
/// 悬浮窗纯数学与状态判定工具集（无 Win32 句柄依赖，便于完整单元测试覆盖）。
/// </summary>
internal static class HudLayoutMath
{
    public const double MinOpacity = 0.30;
    public const double MaxOpacity = 1.00;
    public const double DefaultOpacity = 0.72;
    public const double ClickThroughOpacityFactor = 0.72;

    public readonly record struct SnapResult(Point Location, HudDockEdge DockEdge);

    public readonly record struct ExpandedLayoutResult(
        Rectangle TargetBounds,
        bool ExpandsUpward,
        bool ExpandsLeftward);

    /// <summary>
    /// 钳制坐标在所在屏幕工作区内，并在接近左/右/上边缘时自动磁吸。
    /// </summary>
    public static SnapResult ClampAndSnapCapsule(
        Point proposed,
        Size capsuleSize,
        Rectangle workArea,
        int snapDistancePx,
        bool allowSnap = true)
    {
        int maxLeft = Math.Max(workArea.Left, workArea.Right - capsuleSize.Width);
        int maxTop = Math.Max(workArea.Top, workArea.Bottom - capsuleSize.Height);

        int x = Math.Clamp(proposed.X, workArea.Left, maxLeft);
        int y = Math.Clamp(proposed.Y, workArea.Top, maxTop);
        HudDockEdge edge = HudDockEdge.None;

        if (allowSnap && snapDistancePx > 0)
        {
            int distLeft = Math.Abs(x - workArea.Left);
            int distRight = Math.Abs(workArea.Right - (x + capsuleSize.Width));
            int distTop = Math.Abs(y - workArea.Top);

            bool nearLeft = distLeft <= snapDistancePx;
            bool nearRight = distRight <= snapDistancePx;
            bool nearTop = distTop <= snapDistancePx;

            if (nearLeft || nearRight || nearTop)
            {
                // 若同时靠近顶边和左右边，优先贴更近的那一边；等距优先左右侧边
                int bestHorizontal = Math.Min(nearLeft ? distLeft : int.MaxValue, nearRight ? distRight : int.MaxValue);
                if (nearTop && distTop < bestHorizontal)
                {
                    y = workArea.Top;
                    edge = HudDockEdge.Top;
                }
                else if (nearLeft && (!nearRight || distLeft <= distRight))
                {
                    x = workArea.Left;
                    edge = HudDockEdge.Left;
                }
                else if (nearRight)
                {
                    x = Math.Max(workArea.Left, workArea.Right - capsuleSize.Width);
                    edge = HudDockEdge.Right;
                }
            }
        }
        else
        {
            // 非吸附状态下若恰好紧贴三边仍可识别当前贴边状态
            if (x == workArea.Left)
            {
                edge = HudDockEdge.Left;
            }
            else if (x + capsuleSize.Width == workArea.Right)
            {
                edge = HudDockEdge.Right;
            }
            else if (y == workArea.Top)
            {
                edge = HudDockEdge.Top;
            }
        }

        return new SnapResult(new Point(x, y), edge);
    }

    /// <summary>
    /// 当悬浮窗从展开态、贴边细光条或过渡动画中开始拖拽并即时收起为极简胶囊时，
    /// 计算既尽量贴近原胶囊锚点、又确保鼠标指针稳稳落在胶囊内部且位于工作区内的胶囊左上角坐标。
    /// </summary>
    public static Point ComputeDragCollapseAnchor(
        Point currentCursor,
        Point dragAnchorStart,
        Size compactSize,
        Rectangle workArea,
        int gripPaddingX = 16,
        int gripPaddingY = 10)
    {
        int width = Math.Max(1, compactSize.Width);
        int height = Math.Max(1, compactSize.Height);
        int padX = Math.Clamp(gripPaddingX, 0, width / 2);
        int padY = Math.Clamp(gripPaddingY, 0, height / 2);

        // 恒满足 minX <= maxX、minY <= maxY，彻底避免向上/向左展开或贴边态拖拽时 Clamp 区间倒置
        int minX = currentCursor.X - width + padX;
        int maxX = currentCursor.X - padX;
        int minY = currentCursor.Y - height + padY;
        int maxY = currentCursor.Y - padY;

        int alignedX = Math.Clamp(dragAnchorStart.X, minX, maxX);
        int alignedY = Math.Clamp(dragAnchorStart.Y, minY, maxY);

        return ClampAndSnapCapsule(
            new Point(alignedX, alignedY),
            new Size(width, height),
            workArea,
            snapDistancePx: 0,
            allowSnap: false).Location;
    }

    /// <summary>
    /// 根据极简胶囊当前在屏幕中的位置，自动向屏幕内侧展开详情面板（确保不溢出工作区且覆盖原胶囊区域）。
    /// </summary>
    public static ExpandedLayoutResult ComputeExpandedBounds(
        Rectangle anchorCapsule,
        Size expandedSize,
        Rectangle workArea)
    {
        int centerX = anchorCapsule.Left + anchorCapsule.Width / 2;
        int workMidX = workArea.Left + workArea.Width / 2;
        bool expandsLeftward = centerX > workMidX;

        int x = expandsLeftward
            ? anchorCapsule.Right - expandedSize.Width
            : anchorCapsule.Left;

        // 若单向放不下则自动翻转并钳制
        if (x < workArea.Left)
        {
            x = workArea.Left;
            expandsLeftward = false;
        }
        else if (x + expandedSize.Width > workArea.Right)
        {
            x = Math.Max(workArea.Left, workArea.Right - expandedSize.Width);
            expandsLeftward = true;
        }

        int spaceBelow = workArea.Bottom - anchorCapsule.Top;
        int spaceAbove = anchorCapsule.Bottom - workArea.Top;
        bool expandsUpward;
        if (spaceBelow >= expandedSize.Height)
        {
            // 位于屏幕下半区时优先向上展开（更符合“向内侧展开”直觉）
            int centerY = anchorCapsule.Top + anchorCapsule.Height / 2;
            int workMidY = workArea.Top + workArea.Height / 2;
            expandsUpward = centerY > workMidY && spaceAbove >= expandedSize.Height;
        }
        else
        {
            expandsUpward = spaceAbove >= spaceBelow;
        }

        int y = expandsUpward
            ? anchorCapsule.Bottom - expandedSize.Height
            : anchorCapsule.Top;

        y = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - expandedSize.Height));

        return new ExpandedLayoutResult(
            new Rectangle(x, y, expandedSize.Width, expandedSize.Height),
            expandsUpward,
            expandsLeftward);
    }

    /// <summary>
    /// 计算贴边自动隐藏后 4-6px 彩色细光条的目标位置与尺寸。
    /// </summary>
    public static Rectangle ComputeDockedStripBounds(
        Rectangle anchorCapsule,
        HudDockEdge edge,
        Rectangle workArea,
        int stripThicknessPx,
        int stripLengthPx)
    {
        int thickness = Math.Max(4, stripThicknessPx);
        int length = Math.Max(28, stripLengthPx);

        switch (edge)
        {
            case HudDockEdge.Left:
            {
                int cy = anchorCapsule.Top + anchorCapsule.Height / 2;
                int y = Math.Clamp(cy - length / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - length));
                return new Rectangle(workArea.Left, y, thickness, length);
            }
            case HudDockEdge.Right:
            {
                int cy = anchorCapsule.Top + anchorCapsule.Height / 2;
                int y = Math.Clamp(cy - length / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - length));
                return new Rectangle(workArea.Right - thickness, y, thickness, length);
            }
            case HudDockEdge.Top:
            {
                int cx = anchorCapsule.Left + anchorCapsule.Width / 2;
                int x = Math.Clamp(cx - length / 2, workArea.Left, Math.Max(workArea.Left, workArea.Right - length));
                return new Rectangle(x, workArea.Top, length, thickness);
            }
            default:
                return anchorCapsule;
        }
    }

    /// <summary>
    /// 贴边细光条的鼠标滑出感应热区（稍微外扩几个像素以便边缘触发更顺滑）。
    /// </summary>
    public static Rectangle ComputeDockRevealHotzone(Rectangle stripBounds, HudDockEdge edge, int padPx)
    {
        int pad = Math.Max(2, padPx);
        return edge switch
        {
            HudDockEdge.Left => new Rectangle(stripBounds.Left - 2, stripBounds.Top - pad, stripBounds.Width + pad + 2, stripBounds.Height + pad * 2),
            HudDockEdge.Right => new Rectangle(stripBounds.Left - pad, stripBounds.Top - pad, stripBounds.Width + pad + 2, stripBounds.Height + pad * 2),
            HudDockEdge.Top => new Rectangle(stripBounds.Left - pad, stripBounds.Top - 2, stripBounds.Width + pad * 2, stripBounds.Height + pad + 2),
            _ => stripBounds
        };
    }

    /// <summary>
    /// 判断前台窗口矩形是否全屏覆盖所在显示器的完整边界（区分于仅覆盖工作区的普通最大化窗口）。
    /// </summary>
    public static bool IsWindowCoveringMonitor(Rectangle windowBounds, Rectangle monitorBounds, int tolerancePx = 2)
    {
        if (windowBounds.Width <= 0 || windowBounds.Height <= 0
            || monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
        {
            return false;
        }

        int tol = Math.Max(0, tolerancePx);
        return windowBounds.Left <= monitorBounds.Left + tol
            && windowBounds.Top <= monitorBounds.Top + tol
            && windowBounds.Right >= monitorBounds.Right - tol
            && windowBounds.Bottom >= monitorBounds.Bottom - tol;
    }

    public static double AdjustOpacity(double currentOpacity, int wheelDelta, double step = 0.05)
    {
        double clampedCurrent = double.IsNaN(currentOpacity) || double.IsInfinity(currentOpacity)
            ? DefaultOpacity
            : Math.Clamp(currentOpacity, MinOpacity, MaxOpacity);

        if (wheelDelta == 0)
        {
            return clampedCurrent;
        }

        int notches = Math.Sign(wheelDelta) * Math.Max(1, Math.Abs(wheelDelta) / 120);
        double next = Math.Round(clampedCurrent + notches * step, 2, MidpointRounding.AwayFromZero);
        return Math.Clamp(next, MinOpacity, MaxOpacity);
    }

    public static double ComputeEffectiveOpacity(
        double baseOpacity,
        bool isHovered,
        bool isClickThrough,
        bool isAltTemporaryInteractive,
        bool isWheelPreviewing)
    {
        double normalizedBase = Math.Clamp(baseOpacity, MinOpacity, MaxOpacity);

        if (isWheelPreviewing)
        {
            return normalizedBase;
        }

        if (isClickThrough && !isAltTemporaryInteractive)
        {
            return Math.Clamp(normalizedBase * ClickThroughOpacityFactor, 0.25, 0.72);
        }

        if (isHovered || isAltTemporaryInteractive)
        {
            return MaxOpacity;
        }

        return normalizedBase;
    }

    /// <summary>
    /// Prompt Cache 倒计时条动态渐变色：剩余比例 1.0 -> 0.5 由绿过渡到黄，0.5 -> 0.0 由黄过渡到灰。
    /// </summary>
    public static Color ComputeCacheTtlBarColor(double remainingRatio, Color green, Color yellow, Color gray)
    {
        double r = Math.Clamp(remainingRatio, 0.0, 1.0);
        if (r <= 0.0)
        {
            return gray;
        }

        if (r >= 0.5)
        {
            float t = (float)((r - 0.5) / 0.5); // 0 -> yellow, 1 -> green
            return LerpColor(yellow, green, t);
        }

        float tLow = (float)(r / 0.5); // 0 -> gray, 1 -> yellow
        return LerpColor(gray, yellow, tLow);
    }

    public static Color LerpColor(Color from, Color to, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        int a = (int)Math.Round(from.A + (to.A - from.A) * k);
        int r = (int)Math.Round(from.R + (to.R - from.R) * k);
        int g = (int)Math.Round(from.G + (to.G - from.G) * k);
        int b = (int)Math.Round(from.B + (to.B - from.B) * k);
        return Color.FromArgb(Math.Clamp(a, 0, 255), Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }

    public static float EaseOutCubic(float t)
    {
        float x = Math.Clamp(t, 0f, 1f);
        float inv = 1f - x;
        return 1f - inv * inv * inv;
    }

    public static Rectangle LerpRectangle(Rectangle from, Rectangle to, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        int x = (int)Math.Round(from.X + (to.X - from.X) * k);
        int y = (int)Math.Round(from.Y + (to.Y - from.Y) * k);
        int w = (int)Math.Round(from.Width + (to.Width - from.Width) * k);
        int h = (int)Math.Round(from.Height + (to.Height - from.Height) * k);
        return new Rectangle(x, y, Math.Max(1, w), Math.Max(1, h));
    }
}
