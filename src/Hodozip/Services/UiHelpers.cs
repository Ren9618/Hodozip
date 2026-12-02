using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hodozip.Services;

internal static class UiHelpers
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "-";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes:N0} B"
            : $"{value:N1} {units[unit]}";
    }

    public static string FormatDateTime(DateTimeOffset? value)
    {
        return value is null ? "-" : value.Value.LocalDateTime.ToString("yyyy/MM/dd HH:mm:ss");
    }

    public static string FormatDateTime(DateTime? value)
    {
        return value is null ? "-" : value.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
    }

    public static void OpenFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = "\"" + path.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// フォルダを開き、指定したファイルを選択状態にする。同じフォルダを開いている
    /// エクスプローラー ウィンドウがあれば、新しいウィンドウを増やさずに前面化して
    /// その中で選択する。
    /// </summary>
    public static void OpenFolderAndSelect(string folderPath, string filePath)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        if (!File.Exists(filePath))
        {
            LogOpenFolder("fallback-folder\t" + folderPath);
            OpenFolder(folderPath);
            return;
        }

        if (TrySelectInExistingExplorerWindow(folderPath, filePath))
        {
            LogOpenFolder("existing-window\t" + folderPath + "\t" + filePath);
            return;
        }

        if (TryExplorerSelect(filePath))
        {
            LogOpenFolder("explorer-select\t" + folderPath + "\t" + filePath);
            return;
        }

        LogOpenFolder("fallback-folder\t" + folderPath);
        OpenFolder(folderPath);
    }

    private static bool TryExplorerSelect(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + filePath.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void LogOpenFolder(string message)
    {
        var logPath = Environment.GetEnvironmentVariable("HODOZIP_OPEN_FOLDER_LOG");
        if (string.IsNullOrWhiteSpace(logPath))
        {
            return;
        }

        try
        {
            File.AppendAllText(logPath, message + Environment.NewLine);
        }
        catch
        {
            // 記録できなくても本来の動作は続ける。
        }
    }

    private static bool TrySelectInExistingExplorerWindow(string folderPath, string filePath)
    {
        object? shellObject = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null)
            {
                return false;
            }

            shellObject = Activator.CreateInstance(shellType);
            if (shellObject is null)
            {
                return false;
            }

            dynamic shell = shellObject;
            dynamic windows = shell.Windows();
            var count = (int)windows.Count;

            for (var index = 0; index < count; index++)
            {
                try
                {
                    dynamic window = windows.Item(index);
                    if (window is null)
                    {
                        continue;
                    }

                    string? location;
                    try
                    {
                        location = (string?)window.Document.Folder.Self.Path;
                    }
                    catch
                    {
                        // インターネット エクスプローラーなどのウィンドウは対象外。
                        continue;
                    }

                    if (string.IsNullOrEmpty(location) || !PathsEqual(location, folderPath))
                    {
                        continue;
                    }

                    var handle = new IntPtr(Convert.ToInt64(window.HWND));
                    if (IsIconic(handle))
                    {
                        ShowWindow(handle, SwRestore);
                    }

                    SetForegroundWindow(handle);

                    dynamic? item = window.Document.Folder.ParseName(Path.GetFileName(filePath));
                    if (item is null)
                    {
                        continue;
                    }

                    // SVSI_SELECT | SVSI_DESELECTOTHERS | SVSI_ENSUREVISIBLE
                    window.Document.SelectItem(item, 1 | 4 | 8);
                    return true;
                }
                catch
                {
                    // 1 つのウィンドウで失敗しても、他のウィンドウを調べる。
                }
            }
        }
        catch
        {
            // シェル COM を利用できない環境では SHOpenFolderAndSelectItems へ任せる。
        }
        finally
        {
            if (shellObject is not null && Marshal.IsComObject(shellObject))
            {
                Marshal.ReleaseComObject(shellObject);
            }
        }

        return false;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    /// <summary>
    /// 既存のファイル・フォルダーと衝突しない連番付きのフォルダー パスを返す。
    /// 実際の作成は行わない。
    /// </summary>
    public static string GetUniqueFolderPath(string baseDirectory, string folderName)
    {
        var candidate = Path.Combine(baseDirectory, folderName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        for (var number = 2; number < 10000; number++)
        {
            var numbered = Path.Combine(baseDirectory, $"{folderName} ({number})");
            if (!File.Exists(numbered) && !Directory.Exists(numbered))
            {
                return numbered;
            }
        }

        return candidate;
    }

    public static void OpenUrl(string url)
    {
        // E2E 用: ブラウザを起動せず、起動要求の URL だけを記録する。
        var logPath = Environment.GetEnvironmentVariable("HODOZIP_OPEN_URL_LOG");
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            try
            {
                File.AppendAllText(logPath, url + Environment.NewLine);
            }
            catch
            {
                // 記録できない場合もブラウザは起動しない（テスト用フックを優先する）。
            }

            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true,
        });
    }
}
