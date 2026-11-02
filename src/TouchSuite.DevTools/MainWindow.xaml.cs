using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TouchSuite.DevTools;

/// <summary>
/// 开发者调试窗口（模仿 InkCanvasForClass 的 DevTools）：
/// 选择项目/模式 → 编译或 AOT 发布 → 运行 → 跟踪日志，全部在一个窗口里完成。
/// 不直接引用主程序，也就不受主程序 TFM/WPF 限制影响。
/// </summary>
public partial class MainWindow : Window
{
    private readonly DotnetRunner _runner;
    private bool _busy;

    // 日志跟踪：记录当前文件与读取偏移，只追加新增内容
    private readonly DispatcherTimer _tailTimer;
    private string? _tailPath;
    private long _tailOffset;

    public MainWindow()
    {
        InitializeComponent();

        string root = FindRepositoryRoot();
        _runner = new DotnetRunner(root);

        AppendOutput($"仓库根目录：{root}\n");
        AppendOutput($"工具运行时：.NET {Environment.Version}  64位={Environment.Is64BitProcess}\n\n");

        foreach (ProjectDefinition project in DotnetRunner.Projects)
            ProjectComboBox.Items.Add(project);

        // 默认直接对准可 AOT 的画布核心：项目 Ink.Core、框架 net10、模式 AOT、勾共享库
        ProjectComboBox.SelectedItem = DotnetRunner.Projects
            .FirstOrDefault(p => p.DisplayName.StartsWith("TouchSuite.Ink.Core", StringComparison.Ordinal));
        if (ProjectComboBox.SelectedIndex < 0)
            ProjectComboBox.SelectedIndex = 0;
        RefreshFrameworkChoices();
        ModeComboBox.SelectedIndex = 3;
        SharedLibraryCheckBox.IsChecked = true;
        RidComboBox.SelectedIndex = 0;

        _tailTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _tailTimer.Tick += (_, _) => PollTail();
        _tailTimer.Start();

        UpdateButtonStates();
    }

    /// <summary>从程序目录向上查找解决方案所在目录。</summary>
    private static string FindRepositoryRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "TouchSuite.sln")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    private ProjectDefinition? SelectedProject => ProjectComboBox.SelectedItem as ProjectDefinition;

    private BuildMode GetSelectedMode() => ModeComboBox.SelectedIndex switch
    {
        1 => BuildMode.Release,
        2 => BuildMode.Publish,
        3 => BuildMode.Aot,
        _ => BuildMode.Debug,
    };

    private string? SelectedTfm => TfmComboBox.SelectedItem as string;

    private string GetSelectedRid()
        => (RidComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "win-x64";

    private bool IsSharedLibrary => SharedLibraryCheckBox.IsChecked == true;

    private void AppendOutput(string text)
    {
        OutputTextBox.AppendText(text);
        OutputTextBox.ScrollToEnd();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateButtonStates();
    }

    private void UpdateButtonStates()
    {
        bool canRun = !_busy && (SelectedProject?.IsExecutable ?? false);
        bool aot = GetSelectedMode() == BuildMode.Aot;

        BuildButton.IsEnabled = !_busy;
        RunButton.IsEnabled = canRun;
        BuildAndRunButton.IsEnabled = canRun;
        KillButton.IsEnabled = canRun;
        CleanButton.IsEnabled = !_busy;
        OpenOutputButton.IsEnabled = !_busy;
        ProjectComboBox.IsEnabled = !_busy;
        ModeComboBox.IsEnabled = !_busy;
        TfmComboBox.IsEnabled = !_busy && TfmComboBox.Items.Count > 0;

        RidComboBox.IsEnabled = aot && !_busy;
        RidLabel.Opacity = aot ? 1.0 : 0.45;
        SharedLibraryCheckBox.IsEnabled = aot && !_busy;
        SharedLibraryCheckBox.Opacity = aot ? 1.0 : 0.45;
    }

    // ================= 项目 / 模式 =================

    private void ProjectComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetTail();
        RefreshFrameworkChoices();
        UpdateButtonStates();

        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        IReadOnlyList<string> tfms = _runner.GetTargetFrameworks(project);
        AppendOutput($"---- 已选择项目：{project.DisplayName}"
                   + (tfms.Count > 0 ? $"（框架：{string.Join(" / ", tfms)}）" : "")
                   + "\n");
        if (GetSelectedMode() == BuildMode.Aot)
            AppendAotPrecheck();
    }

    private void TfmComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetTail();
        UpdateButtonStates();
    }

    /// <summary>
    /// 按当前项目的 csproj 刷新框架下拉框。多目标项目（TargetFrameworks）会列出多个可选框架，
    /// 单目标项目只列一项；切换项目时尽量保留上次选择，不可用时回退到第一项。
    /// </summary>
    private void RefreshFrameworkChoices()
    {
        string? previous = SelectedTfm;
        TfmComboBox.Items.Clear();

        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        IReadOnlyList<string> tfms = _runner.GetTargetFrameworks(project);
        foreach (string tfm in tfms)
            TfmComboBox.Items.Add(tfm);
        if (tfms.Count == 0)
            return;

        int index = previous is null
            ? -1
            : tfms.ToList().FindIndex(t => string.Equals(t, previous, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            index = tfms.ToList().FindIndex(t => t.StartsWith("net10", StringComparison.OrdinalIgnoreCase));
        TfmComboBox.SelectedIndex = index >= 0 ? index : 0;
    }

    private void ModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetTail();
        UpdateButtonStates();

        if (GetSelectedMode() == BuildMode.Aot)
            AppendAotPrecheck();
    }

    /// <summary>
    /// AOT 预检：提前把已知阻塞项打出来，省得等半天发布才发现框架/WPF 不支持。
    /// </summary>
    private void AppendAotPrecheck()
    {
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        string tfm = SelectedTfm ?? "?";
        string? useWpf = _runner.ReadProjectProperty(project, "UseWPF");
        string? useWinForms = _runner.ReadProjectProperty(project, "UseWindowsForms");

        AppendOutput($"\n[AOT 预检] {project.DisplayName}  框架={tfm}  "
                   + $"UseWPF={useWpf ?? "false"}  UseWindowsForms={useWinForms ?? "false"}\n");

        if (tfm.StartsWith("net6", StringComparison.OrdinalIgnoreCase))
            AppendOutput("  - net6 不提供 PublishAot（NativeAOT 从 .NET 7 才有），发布会失败\n");
        if (useWpf == "true")
            AppendOutput("  - WPF 不支持 NativeAOT：会自动改为普通 Release 构建，画布核心仍单独 AOT 发布并复制\n");
        if (useWinForms == "true")
            AppendOutput("  - WinForms 同样不支持 NativeAOT：会自动改为普通 Release 构建\n");
    }

    // ================= 编译 / 发布 =================

    private async void BuildButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        SetBusy(true);
        try
        {
            BuildMode mode = GetSelectedMode();
            AppendOutput($"========== 开始 {ModeName(mode)} {project.DisplayName} ==========\n");
            KillAndReport(project);

            int exitCode = await _runner.RunAsync(project, mode, SelectedTfm ?? "", GetSelectedRid(), IsSharedLibrary,
                new Progress<string>(AppendOutput));

            AppendOutput(exitCode == 0
                ? $"[成功] {project.DisplayName} 完成。\n\n"
                : $"[失败] {project.DisplayName} 返回码 {exitCode}。\n\n");
        }
        catch (Exception ex)
        {
            AppendOutput($"[异常] {ex.Message}\n\n");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RunButton_Click(object sender, RoutedEventArgs e)
    {
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        BuildMode mode = GetSelectedMode();
        AppendOutput($"========== 运行 {project.DisplayName}（{ModeName(mode)}）==========\n");
        AppendOutput(_runner.TryLaunch(project, mode, SelectedTfm, out string message)
            ? $"[成功] {message}\n\n"
            : $"[失败] {message}\n\n");
    }

    private async void BuildAndRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        SetBusy(true);
        try
        {
            BuildMode mode = GetSelectedMode();
            AppendOutput($"========== {ModeName(mode)}并运行 {project.DisplayName} ==========\n");
            KillAndReport(project);

            int exitCode = await _runner.RunAsync(project, mode, SelectedTfm ?? "", GetSelectedRid(), IsSharedLibrary,
                new Progress<string>(AppendOutput));
            if (exitCode != 0)
            {
                AppendOutput($"[失败] 返回码 {exitCode}，跳过运行。\n\n");
                return;
            }

            AppendOutput("正在启动...\n");
            AppendOutput(_runner.TryLaunch(project, mode, SelectedTfm, out string message)
                ? $"[成功] {message}\n\n"
                : $"[失败] {message}\n\n");
        }
        catch (Exception ex)
        {
            AppendOutput($"[异常] {ex.Message}\n\n");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void KillButton_Click(object sender, RoutedEventArgs e)
    {
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        AppendOutput("========== 杀进程 ==========\n");
        KillAndReport(project);
        AppendOutput("\n");
    }

    private void KillAndReport(ProjectDefinition project)
    {
        if (!project.IsExecutable)
        {
            AppendOutput("[杀进程] 该项目只输出 DLL，无需杀进程。\n");
            return;
        }

        int killed = _runner.Kill(project);
        AppendOutput(killed > 0
            ? $"[杀进程] 已结束 {killed} 个 {project.ProcessName} 进程。\n"
            : $"[杀进程] 未发现正在运行的 {project.ProcessName}。\n");
    }

    // ================= 清理 / 打开目录 =================

    private void OpenOutputButton_Click(object sender, RoutedEventArgs e)
    {
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        string? exe = _runner.FindExecutable(project, GetSelectedMode(), SelectedTfm);
        string dir = exe is not null
            ? Path.GetDirectoryName(exe)!
            : Path.Combine(_runner.WorkingDirectory(project), "bin");

        if (!Directory.Exists(dir))
        {
            AppendOutput($"[提示] 目录还不存在：{dir}\n\n");
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        AppendOutput($"[打开] {dir}\n\n");
    }

    /// <summary>删除 src 下所有项目的 bin / obj，本工具自身的产物跳过。</summary>
    private async void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        SetBusy(true);
        try
        {
            AppendOutput("========== 清理 bin/obj ==========\n");

            string selfDir = Path.GetFullPath(AppContext.BaseDirectory);
            var targets = await Task.Run(() => ScanBuildDirectories(_runner.RepositoryRoot))
                .ConfigureAwait(true);
            targets = targets
                .Where(t => !selfDir.StartsWith(Path.GetFullPath(t).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (targets.Count == 0)
            {
                AppendOutput("[完成] 没有需要清理的目录。\n\n");
                return;
            }

            long bytes = await Task.Run(() => SumSize(targets)).ConfigureAwait(true);
            string preview = string.Join("\n", targets.Take(10).Select(t => "  " + t));
            if (targets.Count > 10)
                preview += $"\n  ……（其余 {targets.Count - 10} 个）";

            MessageBoxResult result = MessageBox.Show(this,
                $"将删除以下 {targets.Count} 个目录（{FormatBytes(bytes)}）：\n\n{preview}\n\n"
                + "正在运行的程序会锁住自己的 bin 目录，请先杀进程。此操作不可撤销，是否继续？",
                "清理 bin/obj", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
            {
                AppendOutput("[取消] 已取消。\n\n");
                return;
            }

            (int ok, int fail, long freed) = await Task.Run(() => DeleteDirectories(targets, new Progress<string>(AppendOutput))
                ).ConfigureAwait(true);

            AppendOutput($"[完成] 删除 {ok} 个，失败 {fail} 个，释放 {FormatBytes(freed)}。\n\n");
        }
        catch (Exception ex)
        {
            AppendOutput($"[异常] {ex.Message}\n\n");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static List<string> ScanBuildDirectories(string root)
    {
        string src = Path.Combine(root, "src");
        var list = new List<string>();
        if (!Directory.Exists(src))
            return list;

        foreach (string projectDir in Directory.EnumerateDirectories(src))
        {
            foreach (string name in new[] { "bin", "obj" })
            {
                string dir = Path.Combine(projectDir, name);
                if (Directory.Exists(dir))
                    list.Add(dir);
            }
        }
        return list;
    }

    private static long SumSize(IEnumerable<string> dirs)
    {
        long total = 0;
        foreach (string dir in dirs)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(file).Length; } catch { }
                }
            }
            catch { }
        }
        return total;
    }

    private static (int Ok, int Fail, long Bytes) DeleteDirectories(IEnumerable<string> dirs, IProgress<string> output)
    {
        int ok = 0, fail = 0;
        long bytes = 0;

        foreach (string dir in dirs)
        {
            long size = SumSize(new[] { dir });
            try
            {
                Directory.Delete(dir, true);
                ok++;
                bytes += size;
                output.Report($"[删除] {dir}（{FormatBytes(size)}）\n");
            }
            catch (Exception ex)
            {
                fail++;
                output.Report($"[失败] {dir}：{ex.Message}\n");
            }
        }
        return (ok, fail, bytes);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }

    // ================= 日志跟踪 =================

    private void TailCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        ResetTail();
        AppendOutput(TailCheckBox.IsChecked == true
            ? "\n[跟踪] 已开启，等待该项目产生日志……\n\n"
            : "\n[跟踪] 已关闭。\n\n");
    }

    private void ResetTail()
    {
        _tailPath = null;
        _tailOffset = 0;
    }

    /// <summary>轮询最新日志文件，把新增内容追加到输出框。</summary>
    private void PollTail()
    {
        if (TailCheckBox.IsChecked != true)
            return;
        ProjectDefinition? project = SelectedProject;
        if (project is null)
            return;

        string? path = _runner.FindLatestLog(project, GetSelectedMode(), SelectedTfm);
        if (path is null)
            return;

        if (!string.Equals(path, _tailPath, StringComparison.OrdinalIgnoreCase))
        {
            _tailPath = path;
            long length = 0;
            try { length = new FileInfo(path).Length; } catch { }
            _tailOffset = Math.Max(0, length - 8192);
            AppendOutput($"\n[跟踪] {path}（从末尾 8KB 开始）\n");
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < _tailOffset)
                _tailOffset = 0;
            stream.Seek(_tailOffset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string text = reader.ReadToEnd();
            _tailOffset = stream.Length;
            if (text.Length > 0)
                AppendOutput(text.EndsWith("\n") ? text : text + "\n");
        }
        catch
        {
            // 日志正在写入或已被删除，下一轮再读
        }
    }

    private static string ModeName(BuildMode mode) => mode switch
    {
        BuildMode.Debug => "编译(Debug)",
        BuildMode.Release => "编译(Release)",
        BuildMode.Publish => "发布",
        _ => "AOT 发布",
    };
}
