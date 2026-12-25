using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using FileBlobEmulator.Http;

namespace FileBlobEmulator.Auth;

public sealed record AccessPolicy(string Id, string? Start, string? Expiry, string? Permission);

/// <summary>Stored access policies of a container, queue or table.</summary>
internal static class AccessPolicies
{
    public const string Empty = "[]";

    public static List<AccessPolicy> Load(string json) => JsonSerializer.Deserialize<List<AccessPolicy>>(json) ?? [];
    public static string Save(List<AccessPolicy> policies) => JsonSerializer.Serialize(policies);

    public static List<AccessPolicy> FromXml(XElement? root)
    {
        var policies = new List<AccessPolicy>();
        foreach (var identifier in root?.Elements("SignedIdentifier") ?? [])
        {
            var id = identifier.Element("Id")?.Value;
            if (string.IsNullOrEmpty(id) || id.Length > 64)
                throw StorageException.InvalidXml("A SignedIdentifier needs an Id of 1 to 64 characters.");
            var policy = identifier.Element("AccessPolicy");
            policies.Add(new AccessPolicy(id, Text(policy, "Start"), Text(policy, "Expiry"), Text(policy, "Permission")));
        }

        return policies.Count <= 5
            ? policies
            : throw StorageException.InvalidXml("At most five stored access policies are allowed.");
    }

    public static XElement ToXml(IEnumerable<AccessPolicy> policies) =>
        new("SignedIdentifiers", policies.Select(policy => new XElement("SignedIdentifier",
            new XElement("Id", policy.Id),
            new XElement("AccessPolicy",
                policy.Start is null ? null : new XElement("Start", policy.Start),
                policy.Expiry is null ? null : new XElement("Expiry", policy.Expiry),
                policy.Permission is null ? null : new XElement("Permission", policy.Permission)))));

    private static string? Text(XElement? parent, string name)
    {
        var value = parent?.Element(name)?.Value.Trim();
        if (string.IsNullOrEmpty(value))
            return null;
        if (!name.Equals("Permission", StringComparison.Ordinal) &&
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            throw StorageException.InvalidXml($"'{value}' is not a valid date for {name}.");
        return value;
    }
}
