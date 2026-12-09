using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace CallRecorder.Utils;

public sealed record TargetProcessInfo(uint RootProcessId, string ProcessName);

/// <summary>
/// オーディオセッションのプロセスIDからプロセスツリーを遡り、対象アプリのルートプロセスを解決するヘルパー
/// </summary>
public static class ProcessTreeHelper
{
    public static TargetProcessInfo? ResolveTargetRootProcess(
        uint sessionPid,
        IReadOnlyCollection<string> targetProcessNames)
    {
        if (sessionPid == 0 || targetProcessNames.Count == 0)
        {
            return null;
        }

        var normalizedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in targetProcessNames)
        {
            var normalized = NormalizeProcessName(name);
            if (!string.IsNullOrEmpty(normalized))
            {
                normalizedTargets.Add(normalized);
            }
        }

        if (normalizedTargets.Count == 0)
        {
            return null;
        }

        var snapshot = TakeProcessSnapshot();
        if (!snapshot.ContainsKey(sessionPid))
        {
            return null;
        }

        TargetProcessInfo? topMostMatch = null;
        var visited = new HashSet<uint>();
        var currentPid = sessionPid;

        while (currentPid != 0 && currentPid != 4 && visited.Add(currentPid))
        {
            if (!snapshot.TryGetValue(currentPid, out var entry))
            {
                break;
            }

            if (normalizedTargets.Contains(entry.NameWithoutExe))
            {
                topMostMatch = new TargetProcessInfo(currentPid, entry.NameWithoutExe);
            }

            var parentPid = entry.ParentPid;
            if (parentPid == 0 || parentPid == 4 || parentPid == currentPid)
            {
                break;
            }

            // PID再利用による誤った親子関係を防ぐため、取得可能な場合は開始時刻を検証する
            if (IsParentNewerThanChild(parentPid, currentPid))
            {
                break;
            }

            currentPid = parentPid;
        }

        return topMostMatch;
    }

    private static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    private static unsafe Dictionary<uint, (uint ParentPid, string NameWithoutExe)> TakeProcessSnapshot()
    {
        var result = new Dictionary<uint, (uint ParentPid, string NameWithoutExe)>();
        var snapshotHandle = PInvoke.CreateToolhelp32Snapshot(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);
        if (snapshotHandle.Value == new IntPtr(-1) || snapshotHandle.IsNull)
        {
            return result;
        }

        try
        {
            var entry = new PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>()
            };

            if (!PInvoke.Process32FirstW(snapshotHandle, &entry))
            {
                return result;
            }

            do
            {
                var exeName = entry.szExeFile.ToString();
                var nameWithoutExe = NormalizeProcessName(exeName);
                result[entry.th32ProcessID] = (entry.th32ParentProcessID, nameWithoutExe);
            }
            while (PInvoke.Process32NextW(snapshotHandle, &entry));
        }
        finally
        {
            PInvoke.CloseHandle(snapshotHandle);
        }

        return result;
    }

    private static bool IsParentNewerThanChild(uint parentPid, uint childPid)
    {
        try
        {
            using var child = Process.GetProcessById((int)childPid);
            using var parent = Process.GetProcessById((int)parentPid);
            return parent.StartTime > child.StartTime;
        }
        catch
        {
            // アクセス拒否やプロセス終了済み等で取得できない場合は探索を続行する
            return false;
        }
    }
}
