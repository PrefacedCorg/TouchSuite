using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace TouchSuite.DevTools;

/// <summary>构建模式。AOT 走 <c>dotnet publish -p:PublishAot=true</c>。</summary>
public enum BuildMode
{
    Debug,
    Release,
    Publish,
    Aot,
}

/// <summary>下拉框里的一个可构建项目。</summary>
public sealed class ProjectDefinition
{
    /// <summary>下拉框显示名称。</summary>
    public string DisplayName { get; }

    /// <summary>项目目录（相对仓库根目录）。</summary>
    public string ProjectDirectory { get; }

    /// <summary>是否产出 exe（false 时只允许编译）。</summary>
    public bool IsExecutable { get; }

    /// <summary>可执行文件名（含 .exe）。</summary>
    public string ExecutableName { get; }

    public ProjectDefinition(string displayName, string projectDirectory, bool isExecutable, string executableName)
    {
        DisplayName = displayName;
        ProjectDirectory = projectDirectory;
        IsExecutable = isExecutable;
        ExecutableName = executableName;
    }

    /// <summary>进程名（不含扩展名），杀进程用。</summary>
    public string ProcessName => IsExecutable ? Path.GetFileNameWithoutExtension(ExecutableName) ?? "" : "";

    public override string ToString() => DisplayName;
}

/// <summary>
/// 调用 dotnet CLI 编译/发布/启动目标项目。参数做到"所见即所得"：
/// 输出框里打印的完整命令和实际执行的完全一致，方便对照 AOT 日志排查。
/// </summary>
public sealed class DotnetRunner
{
    public string RepositoryRoot { get; }

    /// <summary>可选项目列表。新增项目（例如以后拆出来的 Ink.Core）在这里补一行即可。</summary>
    public static IReadOnlyList<ProjectDefinition> Projects { get; } = new[]
    {
        new ProjectDefinition("TouchSuite.Ink（主程序）", Path.Combine("src", "TouchSuite.Ink"), true, "TouchSuite.Ink.exe"),
        new ProjectDefinition("TouchSuite.App（启动器）", Path.Combine("src", "TouchSuite.App"), true, "TouchSuite.App.exe"),
        new ProjectDefinition("TouchSuite.Receiver", Path.Combine("src", "TouchSuite.Receiver"), true, "TouchSuite.Receiver.exe"),
        new ProjectDefinition("TouchSuite.HidTouchBridge", Path.Combine("src", "TouchSuite.HidTouchBridge"), true, "TouchSuite.HidTouchBridge.exe"),
        new ProjectDefinition("TouchSuite.HidDump", Path.Combine("src", "TouchSuite.HidDump"), true, "TouchSuite.HidDump.exe"),
        new ProjectDefinition("TouchSuite.Ink.Core（AOT 画布）", Path.Combine("src", "TouchSuite.Ink.Core"), false, ""),
    };

    public DotnetRunner(string repositoryRoot)
    {
        RepositoryRoot = repositoryRoot ?? throw new ArgumentNullException(nameof(repositoryRoot));
    }

    public string WorkingDirectory(ProjectDefinition project)
        => Path.Combine(RepositoryRoot, project.ProjectDirectory);

    /// <summary>
    /// WPF / WinForms 项目不能整体 NativeAOT。选中 AOT 时自动降级为普通 Release 构建：
    /// 宿主只做托管构建，画布核心会由 TouchSuite.Ink 的构建目标按需单独 AOT 发布。
    /// </summary>
    public BuildMode EffectiveMode(ProjectDefinition project, BuildMode mode)
    {
        if (mode != BuildMode.Aot)
            return mode;

        string? wpf = ReadProjectProperty(project, "UseWPF");
        string? winForms = ReadProjectProperty(project, "UseWindowsForms");
        if (string.Equals(wpf, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(winForms, "true", StringComparison.OrdinalIgnoreCase))
            return BuildMode.Release;

        return mode;
    }

    /// <summary>生成 dotnet 命令行参数。tfm 非空时追加 -f，多目标项目据此选择框架。</summary>
    public string BuildArguments(BuildMode mode, string tfm, string rid, bool sharedLibrary)
    {
        string framework = string.IsNullOrWhiteSpace(tfm) ? "" : $" -f {tfm}";
        switch (mode)
        {
            case BuildMode.Debug:
                return $"build -c Debug{framework}";
            case BuildMode.Release:
                return $"build -c Release{framework}";
            case BuildMode.Publish:
                return $"publish -c Release{framework}";
            case BuildMode.Aot:
                var args = $"publish -c Release{framework} -r {rid} -p:PublishAot=true";
                if (sharedLibrary)
                    args += " -p:NativeLib=Shared";
                return args;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    /// <summary>
    /// 读取 csproj 里的目标框架列表：优先 TargetFrameworks（多目标，分号分隔），
    /// 其次 TargetFramework。读不到返回空列表。
    /// </summary>
    public IReadOnlyList<string> GetTargetFrameworks(ProjectDefinition project)
    {
        string? multiple = ReadProjectProperty(project, "TargetFrameworks")
                           ?? ReadProjectProperty(project, "TargetFramework");
        if (string.IsNullOrWhiteSpace(multiple))
            return Array.Empty<string>();

        return multiple
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 在 bin\&lt;配置&gt; 下查找产物 exe。publish/AOT 只认 publish 目录，build 只认非 publish 目录；
    /// tfm 非空时只取该框架目录下的产物，避免多目标时选到别的框架。
    /// </summary>
    public string? FindExecutable(ProjectDefinition project, BuildMode mode, string? tfm = null)
    {
        if (!project.IsExecutable)
            return null;

        string baseDir = Path.Combine(WorkingDirectory(project), "bin", ConfigDirectory(mode));
        if (!Directory.Exists(baseDir))
            return null;

        bool wantPublish = mode is BuildMode.Publish or BuildMode.Aot;
        foreach (string file in Directory
                     .EnumerateFiles(baseDir, project.ExecutableName, SearchOption.AllDirectories)
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            if (file.IndexOf(@"\obj\", StringComparison.OrdinalIgnoreCase) >= 0)
                continue;
            bool inPublish = file.IndexOf(@"\publish\", StringComparison.OrdinalIgnoreCase) >= 0;
            if (inPublish != wantPublish)
                continue;
            if (!string.IsNullOrEmpty(tfm) && !HasTfmSegment(file, tfm))
                continue;
            return file;
        }
        return null;
    }

    /// <summary>查找该项目输出目录里最新的日志文件（TouchSuite.Ink 自己写到 logs\ 下面）。</summary>
    public string? FindLatestLog(ProjectDefinition project, BuildMode mode, string? tfm = null)
    {
        string baseDir = Path.Combine(WorkingDirectory(project), "bin", ConfigDirectory(mode));
        if (!Directory.Exists(baseDir))
            return null;

        return Directory
            .EnumerateFiles(baseDir, "*.log", SearchOption.AllDirectories)
            .Where(p => p.IndexOf(@"\logs\", StringComparison.OrdinalIgnoreCase) >= 0)
            .Where(p => string.IsNullOrEmpty(tfm) || HasTfmSegment(p, tfm))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static bool HasTfmSegment(string path, string tfm)
        => path.IndexOf($@"\{tfm}\", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>读取 csproj 里的单个属性（AOT 预检用）。</summary>
    public string? ReadProjectProperty(ProjectDefinition project, string propertyName)
    {
        string dir = WorkingDirectory(project);
        if (!Directory.Exists(dir))
            return null;

        string? csproj = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
        if (csproj is null)
            return null;

        try
        {
            XDocument doc = XDocument.Load(csproj);
            return doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == propertyName)
                ?.Value.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>异步执行 dotnet，逐行回传输出，返回退出码。</summary>
    public async Task<int> RunAsync(ProjectDefinition project, BuildMode mode, string tfm, string rid,
        bool sharedLibrary, IProgress<string> output)
    {
        BuildMode effective = EffectiveMode(project, mode);
        if (effective != mode)
        {
            output.Report($"[AOT] {project.DisplayName} 是 WPF/WinForms 宿主，不能整体 AOT；"
                        + "改为普通 Release 构建（画布核心按需 AOT 发布并复制）。\n");
        }

        string args = BuildArguments(effective, tfm, rid, sharedLibrary);
        string workingDir = WorkingDirectory(project);

        output.Report($"> dotnet {args}\n  目录：{workingDir}\n");

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = args,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                output.Report(e.Data + "\n");
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                output.Report(e.Data + "\n");
        };
        process.Exited += (_, _) => tcs.TrySetResult(process.ExitCode);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        int exitCode = await tcs.Task.ConfigureAwait(false);
        output.Report($"\n[dotnet 退出码 {exitCode}]\n");
        return exitCode;
    }

    /// <summary>结束该项目的所有进程，返回结束数量。</summary>
    public int Kill(ProjectDefinition project)
    {
        if (!project.IsExecutable)
            return 0;

        int killed = 0;
        foreach (Process p in Process.GetProcessesByName(project.ProcessName))
        {
            try
            {
                p.Kill();
                p.WaitForExit(3000);
                killed++;
            }
            catch
            {
                // 进程可能已退出或无权限，忽略
            }
            finally
            {
                p.Dispose();
            }
        }
        return killed;
    }

    /// <summary>启动该模式下的产物。</summary>
    public bool TryLaunch(ProjectDefinition project, BuildMode mode, string? tfm, out string message)
    {
        BuildMode effective = EffectiveMode(project, mode);
        string? exe = FindExecutable(project, effective, tfm);
        if (string.IsNullOrEmpty(exe))
        {
            string action = effective is BuildMode.Publish or BuildMode.Aot ? "发布" : "编译";
            message = $"未找到 {project.DisplayName} 的产物，请先{action}。";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = true,
            });
            message = $"已启动：{exe}";
            return true;
        }
        catch (Exception ex)
        {
            message = $"启动失败：{ex.Message}";
            return false;
        }
    }

    private static string ConfigDirectory(BuildMode mode)
        => mode == BuildMode.Debug ? "Debug" : "Release";
}
