public sealed class AzureDevOpsOptions
{
    // e.g. "https://dev.azure.com/your-org"
    public string OrganizationUrl { get; set; } = "";
    public string Project { get; set; } = "";

    // Personal Access Token with "Work Items (Read)" scope. Keep it in user-secrets or env vars.
    public string Pat { get; set; } = "";

    public string WorkItemType { get; set; } = "User Story";

    // Empty means ["Active"]. (No default list here: the config binder appends to pre-filled lists.)
    public List<string> ActiveStates { get; set; } = [];

    // Local time of day used for the WIQL ASOF snapshot ("what was active at this moment of the day").
    public string AsOfTime { get; set; } = "12:00";

    // Only count stories whose TimeCamp task lives under this path, e.g. "ITsynch / Suite 3.0". Empty = no filter.
    public string TimeCampTaskRoot { get; set; } = "";
}
