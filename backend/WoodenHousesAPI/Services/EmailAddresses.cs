using MimeKit;

namespace WoodenHousesAPI.Services;

/// <summary>
/// Recipient lists typed into the dashboard compose form ("a@x.com, Name &lt;b@y.com&gt;").
/// Resend rejects anything that isn't user@domain.tld or Name &lt;user@domain.tld&gt;
/// with a 422, so lists are checked before sending.
/// </summary>
public static class EmailAddresses
{
    public static List<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Entries in <paramref name="value"/> that aren't valid addresses.</summary>
    public static List<string> Invalid(string? value) =>
        Split(value).Where(a => !IsValid(a)).ToList();

    public static bool IsValid(string entry)
    {
        if (!MailboxAddress.TryParse(entry, out var mb)) return false;
        var at = mb.Address.LastIndexOf('@');
        if (at <= 0 || at == mb.Address.Length - 1) return false;
        var domain = mb.Address[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        return dot > 0 && dot < domain.Length - 2 && !mb.Address.Any(char.IsWhiteSpace);
    }
}
