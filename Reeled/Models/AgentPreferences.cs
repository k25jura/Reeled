using Reeled.Services.Agents;

namespace Reeled.Models;

/// <summary>What AI agents may do. Nothing until the user turns it on; what leaves the PC or removes clips is a second step.</summary>
public class AgentPreferences
{
    public bool Enabled { get; set; }
    public bool Read { get; set; } = true;
    public bool Organize { get; set; } = true;
    public bool Create { get; set; } = true;
    public bool ShareAndDelete { get; set; }
    /// <summary>Whether Reeled asks each time. Turned off here or with "don't ask again" in the question itself.</summary>
    public bool AskBeforeSharing { get; set; } = true;
    public bool AskBeforeDeleting { get; set; } = true;

    public bool Allows(AgentPermission permission) => Enabled && permission switch
    {
        AgentPermission.Read => Read,
        AgentPermission.Organize => Organize,
        AgentPermission.Create => Create,
        AgentPermission.ShareAndDelete => ShareAndDelete,
        _ => false
    };
}
