using System;
using System.Runtime.InteropServices;
using Application = System.Windows.Application;
using System.Windows.Interop;
using DockerDashboard.Cli;

namespace DockerDashboard.ViewModels;

// CLI 來源的確認點改道：GUI 照舊跳框，CLI 記拒絕與建議、不跳框
public partial class MainViewModel
{
    // GUI 來源：執行 askGui；CLI 來源：帶 requiredFlag 即放行，否則記拒絕並回 false
    internal bool ConfirmOrReject(CliConflict conflict, string message, string? requiredFlag,
        Func<bool> askGui, params CliSuggestion[] fixes)
    {
        var cli = CliScope.Current;
        if (cli == null) return askGui();
        if (requiredFlag != null && cli.HasFlag(requiredFlag)) return true;

        cli.Reject(conflict, message, requiredFlag, fixes);
        return false;
    }

    // 忙碌出口在覆寫 StatusMessage 之前呼叫，訊息才帶得到目前在跑什麼
    private void RejectBusyForCli() =>
        CliScope.Current?.Reject(CliConflict.Busy, "後端有操作進行中：" + StatusMessage, null,
            new CliSuggestion("dd cancel", "取消進行中的操作，或稍後重試"));

    // 主視窗被模態對話框擋住時為 true（模態視窗開啟時 WPF 會停用擁有者視窗）
    internal Func<bool> IsModalDialogOpen { get; set; } = () =>
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var main = Application.Current.MainWindow;
            if (main == null) return false;
            var handle = new WindowInteropHelper(main).Handle;
            return handle != IntPtr.Zero && !IsWindowEnabled(handle);
        }) ?? false;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
}
