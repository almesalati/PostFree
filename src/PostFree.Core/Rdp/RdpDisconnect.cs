namespace PostFree.Core.Rdp;

/// <summary>Disconnect reasons of the Remote Desktop client (the ActiveX control's OnDisconnected codes, as Microsoft documents them).</summary>
public static class RdpDisconnect
{
    /// <summary>The user, the remote user or the server (sign-out) ended the session: nothing to report.</summary>
    public static bool IsNormal(int reason) => reason is 1 or 2 or 3;

    /// <summary>A sentence for the documented codes; others give their number.</summary>
    public static string Describe(int reason) => reason switch
    {
        1 => "Disconnected.",
        2 => "The session was ended remotely by a user.",
        3 => "The session was ended by the server.",
        260 or 520 or 1288 or 1540 => "The host name couldn't be resolved: check the name and DNS.",
        262 or 518 or 774 => "Out of memory.",
        264 or 1796 => "The connection timed out.",
        516 => "Couldn't reach the host: it's off, the address or port is wrong, or a firewall blocks it.",
        772 or 1028 or 2308 => "The connection was lost (network or server).",
        776 or 2052 => "The address isn't valid.",
        1030 or 1286 or 1542 or 1798 or 2310 or 2311 or 2566 or 2822 or 3078 => "The secure channel to the host couldn't be set up (encryption or certificate data).",
        2055 => "Sign-in failed: the user name or password is incorrect.",
        2056 => "Licence negotiation with the server failed.",
        2567 => "The user has no account on the remote computer.",
        2823 => "The account is disabled.",
        3079 => "The account is restricted (sign-in hours, workstations or a blank password).",
        3335 => "The account is locked out.",
        3591 => "The account has expired.",
        3847 => "The password has expired.",
        4615 => "The password must be changed before the first sign-in.",
        5639 or 5895 => "Credentials can't be delegated to this server (policy or mutual authentication).",
        6151 => "No authority could be contacted for authentication: check the domain.",
        6919 => "The server's certificate has expired.",
        7175 => "The smart card PIN is incorrect.",
        8455 => "The server doesn't accept saved credentials: enter the password again.",
        8711 => "The smart card is blocked.",
        _ => $"Disconnected (code {reason}).",
    };
}
