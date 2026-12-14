namespace Scm4287.Inventory;

public sealed class InventorySettings
{
    public int AssignmentNumber { get; set; }
    public string Project { get; set; } = string.Empty;
    public int InitialCapacity { get; set; }
    public int RuleLimit { get; set; }
    public Dictionary<string, int> ResourceCapacities { get; set; } = new();
}
