using ProteusAutoEngine.Library;
using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Routing;

public sealed record ValidationResult(List<string> Errors, List<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

public static class NetlistValidator
{
    public static ValidationResult Validate(
        CircuitSpec spec,
        IReadOnlyDictionary<string, LibEntry> libMap,
        IReadOnlyDictionary<string, List<PinEndpoint>> pinMap)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in spec.Components)
        {
            if (string.IsNullOrWhiteSpace(c.Ref))
                errors.Add("Ada komponen dengan 'ref' kosong.");
            else if (!seenRefs.Add(c.Ref))
                errors.Add($"Duplikasi ref komponen: '{c.Ref}'.");

            if (!libMap.ContainsKey(c.Ref))
                errors.Add($"Komponen '{c.Ref}' ({c.LibraryPart}) tidak ditemukan di library Proteus.");
        }

        var connectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pinOwnerNet = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var net in spec.Nets)
        {
            if (string.IsNullOrWhiteSpace(net.Name))
                errors.Add("Ada net tanpa nama.");
            if (net.Pins.Count < 2)
                errors.Add($"Net '{net.Name}' hanya memiliki {net.Pins.Count} pin (minimal 2).");

            var outputDrivers = new List<string>();
            foreach (var pr in net.Pins)
            {
                if (!pinMap.TryGetValue(pr.Ref, out var eps))
                {
                    errors.Add($"Net '{net.Name}': komponen '{pr.Ref}' tidak ditemukan.");
                    continue;
                }
                var ep = ResolvePin(eps, pr.Pin);
                if (ep is null)
                {
                    string avail = string.Join(", ", eps.Select(e => string.IsNullOrEmpty(e.PinNumber) ? e.PinName : $"{e.PinName}/{e.PinNumber}"));
                    errors.Add($"Net '{net.Name}': pin '{pr.Pin}' tidak ada di '{pr.Ref}'. Pin tersedia: [{avail}].");
                    continue;
                }

                string key = $"{pr.Ref}#{ep.PinIndex}";
                if (pinOwnerNet.TryGetValue(key, out var existingNet) && !string.Equals(existingNet, net.Name, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Pin '{pr.Ref}.{ep.PinName}' terhubung ganda ke net '{existingNet}' dan '{net.Name}'.");
                pinOwnerNet[key] = net.Name;
                connectedKeys.Add(key);

                if (ep.Direction == PinDirection.Output)
                    outputDrivers.Add($"{pr.Ref}.{ep.PinName}");
            }

            if (outputDrivers.Count > 1)
                errors.Add($"Output conflict (short circuit) pada net '{net.Name}': [{string.Join(", ", outputDrivers)}].");
        }

        foreach (var (compRef, eps) in pinMap)
        {
            foreach (var ep in eps)
            {
                if (ep.Direction == PinDirection.Input && !connectedKeys.Contains($"{compRef}#{ep.PinIndex}"))
                {
                    warnings.Add($"Floating input pada '{compRef}.{ep.PinName}' (pin {(string.IsNullOrEmpty(ep.PinNumber) ? "-" : ep.PinNumber)}).");
                }
            }
        }

        return new ValidationResult(errors, warnings);
    }

    public static PinEndpoint? ResolvePin(List<PinEndpoint> eps, string pinQuery)
    {
        return eps.FirstOrDefault(e => string.Equals(e.PinName, pinQuery, StringComparison.OrdinalIgnoreCase))
               ?? eps.FirstOrDefault(e => !string.IsNullOrEmpty(e.PinNumber) && string.Equals(e.PinNumber, pinQuery, StringComparison.OrdinalIgnoreCase))
               ?? (pinQuery == "OUT" && eps.Count == 1 ? eps[0] : null)
               ?? (pinQuery == "IN" && eps.Count == 1 ? eps[0] : null);
    }
}
