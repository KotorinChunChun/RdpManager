using System.Text.Json;

namespace RdpManager.Core;

public static class ProfileClipboard
{
    private const string Header = "RdpManager Profiles v1";
    private const int MaximumLength = 2 * 1024 * 1024;

    public static string Format(IEnumerable<Profile> profiles)
    {
        var data = profiles.Select(profile => profile with { LastConnectedAt = null, LastWindowDetached = null, LastMethod = default, AutoRecording = null }).ToArray();
        string text = Header + "\n" + JsonSerializer.Serialize(data, ProfileStore.JsonOptions);
        if (text.Length > MaximumLength)
            throw new InvalidDataException("一度にコピーできるサイズを超えています。");
        return text;
    }

    public static IReadOnlyList<Profile> Parse(string text)
    {
        int separator = text.IndexOf('\n');
        if (separator < 0 || !text.AsSpan(0, separator).TrimEnd('\r').SequenceEqual(Header) || text.Length > MaximumLength)
            throw new InvalidDataException("RdpManager でコピーした接続先を貼り付けてください。");
        try
        {
            var profiles = JsonSerializer.Deserialize<Profile?[]>(text[(separator + 1)..], ProfileStore.JsonOptions);
            if (profiles is not { Length: > 0 })
                throw new InvalidDataException("貼り付ける接続先がありません。");
            return ProfileStore.Validate(profiles).Select(profile => profile with { LastMethod = default, AutoRecording = null }).ToArray();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("コピーした接続先の形式を確認してください。", ex);
        }
    }

    public static string? AvailableDuplicateName(string name, IEnumerable<string> existingNames, int maximumSuffix)
    {
        var occupied = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int suffix = 2; suffix <= maximumSuffix; suffix++)
        {
            string suggested = FormattableString.Invariant($"{name}_{suffix}");
            if (!occupied.Contains(suggested))
                return suggested;
        }
        return null;
    }
}
