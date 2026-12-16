using System;
using System.Windows.Forms;
using RemoteHub.Setup.Core;

namespace RemoteHub.Setup.Agent
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            System.Threading.Mutex mutex;
            if (!SingleInstance.TryAcquire("RemoteHubSetup", out mutex))
            {
                MessageBox.Show("RemoteHub 설치 프로그램이 이미 실행 중입니다.", "RemoteHub Agent 설치");
                return;
            }
            try { Application.Run(new AgentWizard(AppDomain.CurrentDomain.BaseDirectory, SetupFolder.OpenLog("agent-setup"))); }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.IO.IOException)
            {
                MessageBox.Show("설치 프로그램을 시작할 수 없습니다. 관리자 권한으로 실행하세요.\n" + ex.Message, "RemoteHub Agent 설치", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            GC.KeepAlive(mutex);
        }
    }
}
