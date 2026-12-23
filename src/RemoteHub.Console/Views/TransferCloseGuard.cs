using System.Windows;
using RemoteHub.Console.Services;

namespace RemoteHub.Console.Views;

/// <summary>Closing the file window or the program stops its transfers: asks first while any is running or waiting.</summary>
public sealed class TransferCloseGuard(IDialogService dialogs)
{
    /// <summary>Set while the program closes the windows itself (logout, expired session, exit): a question there would hold them up.</summary>
    public bool Off { get; set; }

    public void Watch(Window window, Func<bool> transferring, string question)
    {
        bool asking = false, agreed = false;
        window.Closing += (_, e) =>
        {
            if (Off || agreed || !transferring()) return;
            e.Cancel = true;
            if (asking) return;
            asking = true;
            // Asked after this event: while a window is closing, a session that expires behind the question could not close it.
            window.Dispatcher.BeginInvoke(() =>
            {
                try { agreed = dialogs.Confirm("진행 중이거나 대기 중인 파일 전송이 있습니다. 닫으면 남은 전송이 중단됩니다.\n" + question, "파일 전송", defaultNo: true); }
                finally { asking = false; }
                if (agreed) window.Close();
            });
        };
    }
}
