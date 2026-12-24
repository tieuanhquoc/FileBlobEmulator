namespace FileBlobEmulator.Http;

/// <summary>A protocol error. The dispatcher turns it into the response format of the service.</summary>
public sealed class StorageException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>Extra response headers, such as Content-Range on an unsatisfiable range.</summary>
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static StorageException InvalidHeader(string name, string? value) =>
        new(400, "InvalidHeaderValue", $"The value '{value}' for HTTP header '{name}' is not in the correct format.");

    public static StorageException InvalidQuery(string name, string? value) =>
        new(400, "InvalidQueryParameterValue", $"The value '{value}' for query parameter '{name}' is invalid.");

    public static StorageException OutOfRange(string message) => new(400, "OutOfRangeInput", message);
    public static StorageException InvalidXml(string message) => new(400, "InvalidXmlDocument", message);

    public static StorageException MissingHeader(string name) =>
        new(400, "MissingRequiredHeader", $"The required header '{name}' is missing.");

    public static StorageException NotImplemented(string what) =>
        new(501, "NotImplemented", $"{what} is not supported by this server.");

    public static StorageException ConditionNotMet() =>
        new(412, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.");
}
