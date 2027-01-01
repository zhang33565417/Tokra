#nullable enable

using System.Drawing;
using System.Windows.Forms;
using Tokra.Theme;

namespace Tokra.UI.Controls;

/// <summary>模态对话框的背景遮罩。仅覆盖所属看板，不接收焦点和鼠标输入。</summary>
internal sealed class DialogBackdrop : Form
{
    private DialogBackdrop()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(4, 12, 19);
        Opacity = DarkPalette.Current.IsLight ? .32 : .54;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            const int wsExTransparent = 0x20, wsExToolWindow = 0x80, wsExNoActivate = 0x08000000;
            cp.ExStyle |= wsExTransparent | wsExToolWindow | wsExNoActivate;
            return cp;
        }
    }

    internal static void Attach(Form dialog)
    {
        DialogBackdrop? shade = null;
        dialog.Load += (_, _) =>
        {
            if (!dialog.Modal || dialog.Owner is not DetailDashboardForm { Visible: true } owner
                || owner.WindowState == FormWindowState.Minimized) return;

            // WinForms 要求 Show 时窗体处于启用状态。鼠标穿透和不抢焦点由扩展样式负责。
            var overlay = new DialogBackdrop { Bounds = owner.RectangleToScreen(owner.ClientRectangle) };
            shade = overlay;
            void FollowOwner(object? sender, EventArgs args)
            {
                if (!overlay.IsDisposed && !owner.IsDisposed && owner.WindowState != FormWindowState.Minimized)
                    overlay.Bounds = owner.RectangleToScreen(owner.ClientRectangle);
            }
            owner.LocationChanged += FollowOwner;
            owner.SizeChanged += FollowOwner;
            overlay.Disposed += (_, _) =>
            {
                owner.LocationChanged -= FollowOwner;
                owner.SizeChanged -= FollowOwner;
            };
            try
            {
                overlay.Show(owner);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 窗口在关闭或系统拒绝创建浮层时仍允许用户打开原有对话框。
                System.Diagnostics.Debug.WriteLine(error);
                overlay.Dispose();
                shade = null;
            }
        };
        dialog.VisibleChanged += (_, _) =>
        {
            if (!dialog.Visible)
            {
                shade?.Dispose();
                shade = null;
            }
        };
        dialog.Disposed += (_, _) => shade?.Dispose();
    }
}
