using System.Windows.Media;
using System.Windows.Media.Imaging;
using RemoteHub.Console.Services;

namespace RemoteHub.E2E.Tests;

/// <summary>Non-UI dialog service: confirms everything, answers prompts from a queue, records errors.</summary>
public sealed class FakeDialogs : IDialogService
{
    public Queue<string?> Prompts { get; } = new();
    public List<string> Errors { get; } = new();

    public (ConflictChoice Choice, bool ForAll) AskConflict(string path, bool several) => (ConflictChoice.Overwrite, true);
    public bool Confirm(string message, string title, bool defaultNo = false) => true;
    public void Info(string message, string title = "RemoteHub") { }
    public void Error(string message, string title = "오류") => Errors.Add(title + ": " + message);
    public string? Prompt(string title, string label, string defaultValue = "", bool isPassword = false) =>
        Prompts.Count > 0 ? Prompts.Dequeue() : defaultValue;
    public string? PromptPassword(string title, string label, Func<string, Task<string?>> check)
    {
        while (Prompts.Count > 0 && Prompts.Dequeue() is { } entered)
        {
            if (check(entered).GetAwaiter().GetResult() is not { } problem) return entered;
            Errors.Add(problem);
        }
        return null;
    }
    public RemoteHub.Console.Models.ReleaseTarget? Target { get; set; }
    public RemoteHub.Console.Models.ReleaseTarget? PickReleaseTarget(IReadOnlyList<RemoteHub.Console.Models.NamedItem> groups, RemoteHub.Console.Models.ReleaseTarget current) => Target;
    public string[]? PickFiles(string filter) => null;
    public string? PickFolder() => null;
    public void CopyText(string text) { }
}

public static class TestUtil
{
    /// <summary>Solid-color JPEG (what the Helper's TileEncoder produces for a tile).</summary>
    public static byte[] Jpeg(int width, int height, byte r, byte g, byte b)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4) { pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255; }
        var src = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var enc = new JpegBitmapEncoder { QualityLevel = 90 };
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static async Task Eventually(Func<Task<bool>> condition, string because, int timeoutMs = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting: " + because);
            await Task.Delay(50);
        }
    }

    public static Task Eventually(Func<bool> condition, string because, int timeoutMs = 20000) =>
        Eventually(() => Task.FromResult(condition()), because, timeoutMs);

    public static async Task<T> WithTimeout<T>(this Task<T> task, int ms = 20000)
    {
        if (await Task.WhenAny(task, Task.Delay(ms)) != task) throw new TimeoutException("task timed out");
        return await task;
    }
}
