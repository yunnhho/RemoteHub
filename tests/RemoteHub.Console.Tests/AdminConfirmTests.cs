using System.Net;
using System.Windows.Controls;
using RemoteHub.Console.Models;
using RemoteHub.Console.ViewModels;
using RemoteHub.Console.Views;

namespace RemoteHub.Console.Tests;

/// <summary>What the admin window asks before it acts, and what it says afterwards.</summary>
public class AdminConfirmTests
{
    private static async Task<(AdminViewModel vm, Harness h)> LoadedAsync()
    {
        var (vm, h) = AdminViewModelTests.Make();
        await vm.LoadAllAsync();
        vm.SelectedCustomer = vm.Customers[0];
        vm.SelectedDevice = vm.Devices[0];
        vm.SelectedUser = vm.Users[0];
        vm.SelectedCode = vm.Codes[0];
        await Harness.WaitUntil(() => vm.Permissions.Count == 1 && !vm.IsBusy);
        h.Http.Requests.Clear();
        h.Http.Bodies.Clear();
        return (vm, h);
    }

    private static int Changes(Harness h) => h.Http.Requests.Count(r => r.Method != HttpMethod.Get);

    [Theory]
    [InlineData("RenameDevice")] [InlineData("RevokeDevice")] [InlineData("ResetHardware")] [InlineData("DeleteDevice")]
    [InlineData("RenameCustomer")] [InlineData("DeleteCustomer")] [InlineData("DeleteCode")] [InlineData("ResetPassword")] [InlineData("SaveSettings")]
    [InlineData("ChangeTarget")] [InlineData("StopRelease")] [InlineData("PickPackage")] [InlineData("PickSignature")] [InlineData("PickUploadTarget")]
    public async Task Cancelled_SaysNothingWasDone(string command)
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        h.Dialogs.ConfirmResult = false;                             // and Prompt answers null
        vm.StatusText = "장비를 삭제했습니다.";                        // left by the action before
        var cmd = (System.Windows.Input.ICommand)vm.GetType().GetProperty(command + "Command")!.GetValue(vm)!;
        var release = command is "ChangeTarget" or "StopRelease" ? vm.Releases[1] : null;
        if (cmd is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand slow) await slow.ExecuteAsync(release);
        else cmd.Execute(release);
        Changes(h).Should().Be(0);
        vm.StatusText.Should().BeEmpty();
        h.Dialogs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ChangeTarget_RefusedOrUnchanged_SaysNothingWasDone()
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        h.Dialogs.ConfirmResult = false;
        foreach (var target in new[] { new ReleaseTarget(false, [0, 1]), new ReleaseTarget(false, [0]) }) // 아니요; the target it has
        {
            h.Dialogs.Target = target;
            vm.StatusText = "배포 대상을 변경했습니다.";
            await vm.ChangeTargetCommand.ExecuteAsync(vm.Releases[1]);
            vm.StatusText.Should().BeEmpty();
        }
        Changes(h).Should().Be(0);

        h.Dialogs.Target = new(false, [0, 1]);
        h.Dialogs.ConfirmResult = true;
        await vm.ChangeTargetCommand.ExecuteAsync(vm.Releases[1]);
        vm.StatusText.Should().Be("배포 대상을 변경했습니다.");
    }

    [Fact]
    public async Task Done_SaysSo()
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        vm.StatusText.Should().Be("장비를 삭제했습니다.");
    }

    [Theory]
    [InlineData("User", "User에서 Admin으로")]
    [InlineData("Admin", "Admin에서 User로")]
    public async Task RoleChange_AsksWithDirectionAndResult(string role, string direction)
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        vm.SelectedUser!.Role = role;
        h.Dialogs.ConfirmResult = false;
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        Changes(h).Should().Be(0);
        vm.StatusText.Should().BeEmpty();
        h.Dialogs.Confirms.Single().Should().Contain("'kim'").And.Contain(direction).And.Contain("그룹별 제어 권한");
        if (role == "User") h.Dialogs.Confirms.Single().Should().Contain("삭제");
        else h.Dialogs.Confirms.Single().Should().Contain("세션은 종료");

        h.Dialogs.ConfirmResult = true;
        await vm.ToggleRoleCommand.ExecuteAsync(null);
        Changes(h).Should().Be(1);
        vm.StatusText.Should().Be("역할을 변경했습니다.");
    }

    [Theory]
    [InlineData(false, "비활성화", "세션이 종료")]
    [InlineData(true, "활성화", "다시 로그인")]
    public async Task Disable_AsksWithDirectionAndResult(bool disabled, string direction, string result)
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        vm.SelectedUser!.Disabled = disabled;
        h.Dialogs.ConfirmResult = false;
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        Changes(h).Should().Be(0);
        h.Dialogs.Confirms.Single().Should().Contain("'kim' 계정을 " + direction).And.Contain(result);

        h.Dialogs.ConfirmResult = true;
        await vm.ToggleDisabledCommand.ExecuteAsync(null);
        Changes(h).Should().Be(1);
        vm.StatusText.Should().Be("계정을 " + direction + "했습니다.");
    }

    /// <summary>The PasswordBox cannot be data-bound: the real window must empty it together with the value.</summary>
    [Fact]
    public void SavedPasswords_LeaveTheirBoxes_AndStayAfterAFailure() => LocalTimeTests.RunSta(() =>
    {
        var (vm, h) = AdminViewModelTests.Make(); using var _ = h;
        var window = new AdminWindow(vm);
        var protection = (PasswordBox)window.FindName("ProtectionBox");
        var initial = (PasswordBox)window.FindName("NewUserPasswordBox");
        var respond = h.Http.Respond;
        h.Http.Respond = r => r.Method == HttpMethod.Get ? respond(r) : new HttpResponseMessage(HttpStatusCode.InternalServerError);
        protection.Password = "Secret-12345";
        initial.Password = "Initial-12345";
        vm.NewUserLogin = "lee";
        vm.SaveSettingsCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        vm.CreateUserCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        (protection.Password, vm.ProtectionPassword, initial.Password, vm.NewUserPassword)
            .Should().Be(("Secret-12345", "Secret-12345", "Initial-12345", "Initial-12345"), "nothing was saved");

        h.Http.Respond = respond;
        vm.SaveSettingsCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        vm.CreateUserCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        (protection.Password, vm.ProtectionPassword, initial.Password, vm.NewUserPassword).Should().Be(("", "", "", ""));
        h.Dialogs.Confirms.Should().BeEmpty("the password was not empty");
    });

    [Fact]
    public async Task IrreversibleActions_SayTheResult_AndDefaultToNo()
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        h.Dialogs.ConfirmResult = false;
        await vm.RevokeDeviceCommand.ExecuteAsync(null);
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        h.Dialogs.Confirms.Should().HaveCount(2).And.OnlyContain(m => m.Contains("'PC'") && m.Contains("등록 코드") && m.Contains("현장 PC"));
        await vm.SaveSettingsCommand.ExecuteAsync(null);             // empty = the protection is removed
        h.Dialogs.DefaultNo.Should().Equal(h.Dialogs.Confirms);

        h.Dialogs.DefaultNo.Clear();
        await vm.DeleteCodeCommand.ExecuteAsync(null);
        await vm.DeleteCustomerCommand.ExecuteAsync(null);
        await vm.ResetHardwareCommand.ExecuteAsync(null);
        h.Dialogs.DefaultNo.Should().BeEmpty("the other questions keep 예");
    }

    [Theory]
    [InlineData(false, "예")]
    [InlineData(true, "아니요")]
    public void ConfirmDialog_DefaultButton(bool defaultNo, string expected) => LocalTimeTests.RunSta(() =>
    {
        var dialog = new MessageDialog("질문", "제목", DialogKind.Question, defaultNo: defaultNo);
        LocalTimeTests.Descendants(dialog).OfType<Button>().Where(b => b.IsDefault).Select(b => b.Content).Should().Equal(expected);
        LocalTimeTests.Descendants(dialog).OfType<Button>().Single(b => b.IsCancel).Content.Should().Be("아니요");
    });

    [Theory]
    [InlineData("all", "전체 PC", "바로 배포")]
    [InlineData("group", "ACME", "바로 배포")]
    [InlineData("none", "대상 없음", "배포하지 않습니다")]
    public async Task Upload_AsksFirst_AndKeepsTheInputWhenRefused(string target, string shown, string effect)
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        var msi = Path.GetTempFileName();
        try
        {
            (vm.ReleaseVersion, vm.ReleasePackagePath, vm.ReleaseSignature) = (" 1.2.0 ", msi, "c2ln");
            vm.ReleaseTarget = target == "all" ? ReleaseTarget.Everyone : new(false, target == "group" ? [1] : []);
            h.Dialogs.ConfirmResult = false;
            await vm.UploadReleaseCommand.ExecuteAsync(null);
            Changes(h).Should().Be(0);
            (vm.ReleaseVersion, vm.ReleasePackagePath, vm.ReleaseSignature, vm.StatusText).Should().Be((" 1.2.0 ", msi, "c2ln", ""));
            h.Dialogs.Confirms.Single().Should().Contain("1.2.0").And.Contain(shown).And.Contain(effect);

            h.Dialogs.ConfirmResult = true;
            await vm.UploadReleaseCommand.ExecuteAsync(null);
            Changes(h).Should().Be(1);
            vm.StatusText.Should().Be("릴리스를 업로드했습니다.");
        }
        finally { File.Delete(msi); }
    }
}
