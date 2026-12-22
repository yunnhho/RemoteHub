using System.Net;
using RemoteHub.Console.ViewModels;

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
    public async Task Cancelled_SaysNothingWasDone(string command)
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        h.Dialogs.ConfirmResult = false;                             // and Prompt answers null
        vm.StatusText = "장비를 삭제했습니다.";                        // left by the action before
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)vm.GetType().GetProperty(command + "Command")!.GetValue(vm)!).ExecuteAsync(null);
        Changes(h).Should().Be(0);
        vm.StatusText.Should().BeEmpty();
        h.Dialogs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task Done_SaysSo()
    {
        var (vm, h) = await LoadedAsync(); using var _ = h;
        await vm.DeleteDeviceCommand.ExecuteAsync(null);
        vm.StatusText.Should().Be("장비를 삭제했습니다.");
    }
}
