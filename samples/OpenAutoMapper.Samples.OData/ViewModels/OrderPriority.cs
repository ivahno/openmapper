namespace OpenAutoMapper.Samples.OData;

// What a developer writes: an int-backed enum stored as its number in a smallint column. A filter sends each value at
// the column's width (a short); Escalated doesn't fit a smallint, so no row holds it and a filter on it sends an int.
public enum OrderPriority
{
    Low,
    Normal,
    High,
    Urgent,
    Escalated = 40000,
}
