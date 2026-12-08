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

public sealed class ExtensionRuleDto
{
    public string? Ext { get; set; }
    /// <summary>delete / off / protect；也接受 1 / 0 / 2。</summary>
    public string? Mode { get; set; }
    public string? Note { get; set; }
}

public sealed class ExtensionsRequest
{
    public List<ExtensionRuleDto>? Rules { get; set; }
    public long? ArchiveMaxFileSizeMb { get; set; }
}

public sealed class RenameTestRequest
{
    public string? SampleName { get; set; }
    public bool? UseBuiltinRules { get; set; }
    public bool? RemoveBracketCodes { get; set; }
    public List<string>? CustomRules { get; set; }
}
