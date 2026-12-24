namespace FileBlobEmulator.Http;

/// <summary>Naming rules shared by containers and queues.</summary>
internal static class ResourceName
{
    public static void Check(string name)
    {
        if (name.Length is < 3 or > 63)
            throw StorageException.OutOfRange("The specified resource name length is not within the permissible limits.");
        var valid = name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') &&
                    name[0] != '-' && name[^1] != '-' && !name.Contains("--", StringComparison.Ordinal);
        if (!valid)
            throw new StorageException(400, "InvalidResourceName", "The specified resource name contains invalid characters.");
    }
}
