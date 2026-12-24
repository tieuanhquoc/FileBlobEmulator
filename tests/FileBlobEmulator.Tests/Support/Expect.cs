using Azure;

namespace FileBlobEmulator.Tests.Support;

public static class Expect
{
    /// <summary>Checks status and error code, because clients decide by the code.</summary>
    public static async Task ErrorAsync(int status, string? code, Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<RequestFailedException>(action);
        Assert.Equal((status, code), (error.Status, error.ErrorCode));
    }

    public static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }
}
