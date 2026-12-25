using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WorkStation;

public partial class MainWindow
{
    private ReviewWindow? _running;

    private void RunAction(Shortcut action, Window owner, bool trial)
    {
        if (_running != null) { _running.Activate(); return; }
        var entries = _settings.Entries.ToArray();
        var steps = action.Steps.Select(s => s with { }).ToArray();
        if (steps.Length == 0) { Warn("请先添加操作步骤。"); return; }
        int blocked = Array.FindIndex(steps, s => s.ReviewPending);
        if (blocked >= 0)
        {
            Warn($"第 {blocked + 1} 步的导入脚本未启用，操作未启动。请右键编辑，核对路径后勾选启用并保存。");
            return;
        }
        bool scripts = steps.Any(s => s.Kind == "Script");
        var dialog = new ReviewWindow(owner, (trial ? "试运行  ·  " : "") + action.Name,
            $"共 {steps.Length} 步   ·   按顺序执行，取消将保留已启动的程序");
        var state = new List<TextBlock>();
        var cyan = (Brush)FindResource("Cyan");
        foreach (var step in steps)
        {
            var status = new TextBlock { Text = step.Optional ? "可选" : "待执行", Foreground = (Brush)FindResource("Sub"),
                Margin = new(10,0,0,0), VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
            DockPanel.SetDock(status, Dock.Right);
            var line = new TextBlock { Text = $"{state.Count + 1:00}   {step.Describe(entries)}",
                TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            var panel = new StackPanel { Children = { new DockPanel { Children = { status, line } } } };
            if (step.Kind == "Script")
                panel.Children.Add(new TextBlock { Text = step.ScriptDetails, TextWrapping = TextWrapping.Wrap,
                    Margin = new(24,5,0,0), Foreground = (Brush)FindResource("Sub"), FontSize = 12 });
            dialog.Row(panel);
            state.Add(status);
        }

        int index = 0, skipped = 0;
        var opened = new List<ProjectItem>();
        var close = dialog.Command("取消");
        var run = dialog.Command(scripts ? "确认并执行" : "开始执行", true);
        dialog.Hint.Text = scripts ? "将用 Windows PowerShell 执行上面的脚本。请确认来源与工作目录，取消等待不会终止脚本。"
            : "会实际执行上述操作。";
        using var cancel = new CancellationTokenSource();
        void Cancel()
        {
            if (!dialog.Busy) { dialog.Close(); return; }
            cancel.Cancel();
            close.IsEnabled = false;
            dialog.Hint.Text = "正在停止后续步骤…";
        }
        close.Click += (_,_) => Cancel();
        dialog.Closing += (_,e) => { if (dialog.Busy) { e.Cancel = true; Cancel(); } };
        dialog.PreviewKeyDown += (_,e) =>
        {
            if (dialog.Busy && e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Cancel(); }
        };
        bool completed = false;
        async Task Execute()
        {
            if (dialog.Busy || index >= steps.Length || cancel.IsCancellationRequested) return;
            dialog.Busy = true;
            run.Visibility = Visibility.Collapsed;
            close.Content = "停止后续";
            try
            {
                for (; index < steps.Length; index++)
                {
                    var step = steps[index];
                    var mark = state[index];
                    mark.Text = "执行中";
                    mark.Foreground = cyan;
                    mark.BringIntoView();
                    dialog.Hint.Text = $"正在执行第 {index + 1} 步，共 {steps.Length} 步。";
                    dialog.Hint.Foreground = cyan;
                    string? error = step.Check(entries);
                    if (error == null)
                    {
                        switch (step.Kind)
                        {
                            case "Project":
                                error = await OpenProject(step.Project(entries)!, opened, cancel.Token);
                                break;
                            case "HudOn":
                            case "HudOff":
                                bool show = step.Kind == "HudOn";
                                if (show != _overlay.IsVisible) TogglePanel(null, EventArgs.Empty);
                                if (show != _overlay.IsVisible) error = "未能更改参数台状态";
                                break;
                            case "Notify":
                                _tray.ShowBalloonTip(3200, action.Name, step.Target, System.Windows.Forms.ToolTipIcon.Info);
                                break;
                            default:
                                error = await Task.Run(() => step.RunBackground(cancel.Token), cancel.Token);
                                break;
                        }
                    }
                    cancel.Token.ThrowIfCancellationRequested();
                    mark.Foreground = error == null ? cyan : Brushes.LightSalmon;
                    mark.Text = error == null ? "完成" : step.Optional ? "已跳过" : "失败";
                    mark.ToolTip = error;
                    if (error != null && !step.Optional)
                    {
                        dialog.Hint.Foreground = Brushes.LightSalmon;
                        dialog.Hint.Text = $"第 {index + 1} 步失败 · {error}" +
                            (step.Kind == "Script" ? "。重试会再次启动脚本，请先确认上次运行的影响。" : "");
                        run.Content = step.Kind == "Script" ? "确认重新执行脚本" : "从此步重试";
                        run.Visibility = Visibility.Visible;
                        return;
                    }
                    if (error != null) skipped++;
                    opened.Clear();
                }
                completed = true;
                dialog.Hint.Text = skipped == 0 ? "所有步骤已完成。" : $"已跳过 {skipped} 个可选步骤，悬停可查看原因。";
                if (skipped > 0) dialog.Hint.Foreground = Brushes.LightSalmon;
            }
            catch (OperationCanceledException)
            {
                state[index].Text = "已停止";
                dialog.Hint.Text = "已取消后续步骤。已发起的操作和脚本可能仍在运行。";
            }
            finally
            {
                dialog.Busy = false;
                close.IsEnabled = true;
                close.Content = "关闭";
            }
            if (!trial && completed && skipped == 0) dialog.Close();
        }

        run.Click += async (_,_) => await Execute();
        if (!trial && !scripts) dialog.ContentRendered += async (_,_) => await Execute();
        _running = dialog;
        try { dialog.ShowDialog(); }
        finally { _running = null; }
        if (!trial && completed)
        {
            MarkUsed(action);
            Dispatcher.InvokeAsync(() => Dismiss(false));
        }
    }
}
