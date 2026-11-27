using System.Net;
using System.Net.Sockets;
using NewLapsGui.Core;

namespace NewLapsGui.Infrastructure.RemoteDesktop;

/// <summary>Naming and command-line helpers for the interactive RDP prompt flow.</summary>
internal static class RdpSessionTarget
{
    private const string TargetPrefix = "TERMSRV/";

    /// <summary>Stable per-computer key used to track overlapping RDP prompt sessions.</summary>
    public static string TargetName(string computerName) => TargetPrefix + computerName;

    /// <summary>The computer name a target name was built from (inverse of <see cref="TargetName"/>).</summary>
    public static string HostFromTargetName(string targetName) => targetName.Substring(TargetPrefix.Length);

    /// <summary>Local-account form (<c>HOST\Account</c>) used to prefill the RDP prompt.</summary>
    public static string LocalUserName(string computerName, string accountName)
    {
        if (!IsSafeHostName(computerName))
        {
            throw new ArgumentException("The computer name is not a safe RDP host.", nameof(computerName));
        }

        if (!IsSafeLocalAccountName(accountName))
        {
            throw new ArgumentException("The account name is not a safe local account.", nameof(accountName));
        }

        return RdpAccountFormatter.Format(computerName, accountName);
    }

    /// <summary>Command line for the in-box RDP client; the host must satisfy <see cref="IsSafeHostName"/>.</summary>
    public static string MstscArguments(string computerName)
    {
        if (!IsSafeHostName(computerName))
        {
            throw new ArgumentException("The computer name is not a safe RDP host.", nameof(computerName));
        }

        return "/v:" + computerName + " /prompt";
    }

    /// <summary>
    /// True only for a DNS/NetBIOS name or an IPv4/IPv6 literal. Underscores remain accepted for
    /// legitimate AD sAMAccountName-derived computer names; command-line metacharacters do not.
    /// </summary>
    public static bool IsSafeHostName(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (IsDottedDecimalCandidate(value))
        {
            return IsIpv4Literal(value);
        }

        if (IPAddress.TryParse(value, out IPAddress? address))
        {
            return address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;
        }

        string host = value.EndsWith(".", StringComparison.Ordinal)
            ? value.Substring(0, value.Length - 1)
            : value;
        if (host.Length == 0 || host.Length > 253 || host.IndexOf(':') >= 0)
        {
            return false;
        }

        int labelStart = 0;
        for (int index = 0; index <= host.Length; index++)
        {
            if (index != host.Length && host[index] != '.')
            {
                continue;
            }

            int labelLength = index - labelStart;
            if (labelLength == 0 || labelLength > 63
                || host[labelStart] == '-' || host[index - 1] == '-')
            {
                return false;
            }

            for (int labelIndex = labelStart; labelIndex < index; labelIndex++)
            {
                char c = host[labelIndex];
                if (!IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                {
                    return false;
                }
            }

            labelStart = index + 1;
        }

        return true;
    }

    /// <summary>
    /// True for an unqualified Windows local account name. Spaces are allowed because this value
    /// is staged in the registry rather than interpolated into the mstsc command line.
    /// </summary>
    public static bool IsSafeLocalAccountName(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 20 || string.IsNullOrWhiteSpace(value)
            || value[0] == '.' || value[value.Length - 1] == '.')
        {
            return false;
        }

        bool onlyDotsOrSpaces = true;
        foreach (char c in value)
        {
            if (c == '.' || c == ' ')
            {
                continue;
            }

            onlyDotsOrSpaces = false;
            if (char.IsControl(c)
                || c is '"' or '/' or '\\' or '[' or ']' or ':' or ';' or '|' or '=' or ','
                    or '+' or '*' or '?' or '<' or '>' or '@')
            {
                return false;
            }
        }

        return !onlyDotsOrSpaces;
    }

    private static bool IsDottedDecimalCandidate(string value)
    {
        bool sawDigit = false;
        foreach (char c in value)
        {
            if (c >= '0' && c <= '9')
            {
                sawDigit = true;
            }
            else if (c != '.')
            {
                return false;
            }
        }

        return sawDigit && value.IndexOf('.') >= 0;
    }

    private static bool IsIpv4Literal(string value)
    {
        string[] parts = value.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (string part in parts)
        {
            if (part.Length == 0 || part.Length > 3)
            {
                return false;
            }

            int octet = 0;
            foreach (char c in part)
            {
                octet = (octet * 10) + (c - '0');
            }

            if (octet > 255)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiLetterOrDigit(char c)
        => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';
}
