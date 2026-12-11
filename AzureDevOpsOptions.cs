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

    // A story that is still active but is no longer the one being worked on (e.g. waiting for a PR to merge)
    // can only be picked up again within this many days of its activation. The last story worked on is also
    // extended for at most this long when nothing else is active.
    public int StaleAfterDays { get; set; } = 7;

    // Only count stories whose TimeCamp task lives under this path, e.g. "ITsynch / Suite 3.0". Empty = no filter.
    public string TimeCampTaskRoot { get; set; } = "";
}
