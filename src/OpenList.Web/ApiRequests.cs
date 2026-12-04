namespace OpenList.Web;

public sealed class KeywordsRequest
{
    public List<string>? Keywords { get; set; }
}

public sealed class ManualRulesRequest
{
    public List<string>? AdFolders { get; set; }
    public List<string>? ProtectedFolders { get; set; }
}

public sealed class QueueSkipRequest
{
    public string? Path { get; set; }
    public string? Reason { get; set; }
}

public sealed class LoginRequest
{
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public sealed class PasswordChangeRequest
{
    public string? CurrentPassword { get; set; }
    public string? NewPassword { get; set; }
}
