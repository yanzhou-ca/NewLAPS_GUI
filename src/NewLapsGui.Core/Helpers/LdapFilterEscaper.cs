using System.Text;

namespace NewLapsGui.Core;

/// <summary>
/// Escapes a value for safe inclusion in an LDAP search filter per RFC 4515, so a
/// user-supplied host name cannot alter the filter (injection-safe — detailed-design §5.5 /
/// §9.2). Each special byte becomes a backslash followed by its two-digit hex code.
/// </summary>
public static class LdapFilterEscaper
{
    public static string Escape(string value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\5c"); break;
                case '*': sb.Append(@"\2a"); break;
                case '(': sb.Append(@"\28"); break;
                case ')': sb.Append(@"\29"); break;
                case '\0': sb.Append(@"\00"); break;
                case '/': sb.Append(@"\2f"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }
}
