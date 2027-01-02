using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShoppingList.Client;

public class PlanResponse
{
    [JsonPropertyName("availableAreas")] public List<AreaPlan> AvailableAreas = new();
    [JsonPropertyName("error")] public string? Error;
    [JsonPropertyName("areas")] public List<AreaPlan> Areas = new();
    [JsonPropertyName("crafts")] public List<CraftPlan> Crafts = new();
    [JsonPropertyName("future")] public List<AreaPlan> Future = new();
    [JsonPropertyName("purchases")] public List<Purchase> Purchases = new();
    [JsonPropertyName("unavailable")] public List<Need> Unavailable = new();
    [JsonPropertyName("cost")] public Dictionary<string, long> Cost = new();
    [JsonPropertyName("money")] public Dictionary<string, long> Money = new();
    [JsonPropertyName("fleaUnlocked")] public bool FleaUnlocked;
    [JsonPropertyName("operations")] public List<JsonElement> Operations = new();

    public PlanResponse Clone() => (PlanResponse)MemberwiseClone();
}

public class AreaPlan
{
    [JsonPropertyName("type")] public int Type;
    [JsonPropertyName("level")] public int Level;
    [JsonPropertyName("ready")] public bool Ready;
    [JsonPropertyName("maxLevel")] public int MaxLevel;
    [JsonPropertyName("locks")] public List<Lock> Locks = new();
    [JsonPropertyName("items")] public List<Need> Items = new();

    public AreaPlan Clone() => (AreaPlan)MemberwiseClone();
}

public class Lock
{
    [JsonPropertyName("kind")] public string Kind = "";
    [JsonPropertyName("area")] public int Area;
    [JsonPropertyName("trader")] public string Trader = "";
    [JsonPropertyName("level")] public int Level;
}

public class CraftPlan
{
    [JsonPropertyName("tpl")] public string Tpl = "";
    [JsonPropertyName("missing")] public int Missing;
    [JsonPropertyName("area")] public int Area;
    [JsonPropertyName("runs")] public int Runs;
    [JsonPropertyName("ingredients")] public List<Need> Ingredients = new();
}

public class Need
{
    [JsonPropertyName("tpl")] public string Tpl = "";
    [JsonPropertyName("required")] public int Required;
    [JsonPropertyName("have")] public int Have;
    [JsonPropertyName("donated")] public int Donated;
    [JsonPropertyName("carried")] public int Carried;
    [JsonPropertyName("rarity")] public int Rarity = -1;
    [JsonPropertyName("missing")] public int Missing;
    [JsonPropertyName("fir")] public bool Fir;
    [JsonPropertyName("tool")] public bool Tool;
    [JsonPropertyName("plan")] public string Plan = "";

    public Need Clone() => (Need)MemberwiseClone();
}

public class Purchase
{
    [JsonPropertyName("tpl")] public string Tpl = "";
    [JsonPropertyName("count")] public int Count;
    [JsonPropertyName("source")] public string Source = "";
    [JsonPropertyName("trader")] public string Trader = "";
    [JsonPropertyName("currency")] public string Currency = "";
    [JsonPropertyName("price")] public long Price;
    [JsonPropertyName("rub")] public long Rub;
}
