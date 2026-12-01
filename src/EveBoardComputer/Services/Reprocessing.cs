using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

internal static class Reprocessing
{
    internal static (long Leftover, List<(long TypeId, long Quantity)> Outputs) Refine(SdeLite sde, long typeId,
        long quantity, double yield)
    {
        var portion = Math.Max(1, sde.PortionSizes.GetValueOrDefault(typeId, 1));
        var portions = quantity / portion;
        var outputs = (sde.TypeMaterials.GetValueOrDefault(typeId) ?? [])
            .Select(x => (x.TypeId, Quantity: checked((long)Math.Floor((double)x.Quantity * portions * yield))))
            .Where(x => x.Quantity > 0).ToList();
        return (quantity % portion, outputs);
    }
}
