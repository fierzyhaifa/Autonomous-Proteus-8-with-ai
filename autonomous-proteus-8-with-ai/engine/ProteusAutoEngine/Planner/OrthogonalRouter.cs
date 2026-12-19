using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Routing;

public sealed record RouteResult(
    List<JunctionNode> Junctions,
    List<WireSegment> Wires,
    List<TerminalStub> Terminals
);

public static class OrthogonalRouter
{
    public const int UnitsPerThou = 2540;
    public const int GridThou = 100;

    private readonly record struct BodyBox(string Ref, int MinX, int MaxX, int MinY, int MaxY);

    public static RouteResult RouteAll(
        CircuitSpec spec,
        IReadOnlyDictionary<string, List<PinEndpoint>> pinMap,
        IReadOnlyList<PlacedComponent>? placedComponents = null,
        int startTerminalUid = 100)
    {
        // Use collision-free rectilinear Steiner-tree router for multi-IC or high-fanout real-wire circuits (> 10 components)
        bool hasRealWireNets = spec.Nets.Any(n => n.UseLabels != true);
        bool useSteiner = placedComponents is not null
                          && hasRealWireNets
                          && (placedComponents.Count > 10 || spec.Nets.Any(n => n.UseLabels != true && n.Pins.Count >= 8));
        if (useSteiner)
            return SteinerGridRouter.RouteAll(spec, pinMap, placedComponents!, startTerminalUid);

        var junctions = new List<JunctionNode>();
        var wires = new List<WireSegment>();
        var terminals = new List<TerminalStub>();
        var bodies = BuildBodyBoxes(placedComponents);

        int nextJuncId = 1;
        int nextWireId = 1;
        int nextTerId = 1;
        int nextTerUid = startTerminalUid;
        int channelSlot = 0;
        int underBusSlot = 0;

        foreach (var net in spec.Nets)
        {
            var resolved = net.Pins
                .Select(pr =>
                {
                    var ep = NetlistValidator.ResolvePin(pinMap[pr.Ref], pr.Pin)
                             ?? throw new InvalidOperationException($"Pin '{pr.Pin}' tidak ditemukan di '{pr.Ref}'.");
                    return (Key: $"COMP:{pr.Ref}:{ep.PinIndex}", Ep: ep);
                })
                .ToList();

            if (resolved.Count < 2) continue;

            if (net.UseLabels == true)
            {
                var downCounterByRef = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var (compKey, ep) in resolved)
                {
                    var stubInfo = MakeTerminalStub(ep, compKey, net.Name, nextTerId++, nextTerUid++, $"W{nextWireId++}", placedComponents, downCounterByRef);
                    terminals.Add(stubInfo.Terminal);
                    wires.Add(stubInfo.Wire);
                }
                continue;
            }

            if (resolved.Count == 2)
            {
                var a = resolved[0];
                var b = resolved[1];
                List<GridPoint> pts;
                var blocker = FindBlockingBox(a.Ep.XThou, a.Ep.YThou, b.Ep.XThou, b.Ep.YThou, bodies);
                if (blocker.HasValue || (a.Ep.XThou > b.Ep.XThou + 200 && a.Ep.YThou != b.Ep.YThou))
                {
                    int busY = blocker.HasValue
                        ? blocker.Value.MinY - 300 - (underBusSlot++ % 4) * 100
                        : Math.Min(a.Ep.YThou, b.Ep.YThou) - 400 - (underBusSlot++ % 3) * 100;
                    int outX = a.Ep.XThou >= b.Ep.XThou ? a.Ep.XThou + 200 : a.Ep.XThou - 200;
                    int inX = a.Ep.XThou >= b.Ep.XThou ? b.Ep.XThou - 200 : b.Ep.XThou + 200;
                    pts = DeduplicateCollinear(new List<GridPoint>
                    {
                        new(a.Ep.XThou, a.Ep.YThou),
                        new(outX, a.Ep.YThou),
                        new(outX, busY),
                        new(inX, busY),
                        new(inX, b.Ep.YThou),
                        new(b.Ep.XThou, b.Ep.YThou)
                    });
                }
                else
                {
                    int chanOff = (channelSlot++ % 5 - 2) * 100;
                    pts = MakeManhattan(a.Ep.XThou, a.Ep.YThou, b.Ep.XThou, b.Ep.YThou, chanOff);
                }
                wires.Add(new WireSegment($"W{nextWireId++}", net.Name, pts, a.Key, b.Key));
                continue;
            }

            // Fan-out N >= 3: build (N - 2) chained 0x01 junctions (max 3 wires per junction)
            // Keep vertical spine strictly between the driver pin and target pins, avoiding component body collisions
            int driverX = resolved[0].Ep.XThou;
            int minTargetX = resolved.Skip(1).Min(r => r.Ep.XThou);
            int maxTargetX = resolved.Skip(1).Max(r => r.Ep.XThou);
            int baseChannelX;
            if (minTargetX > driverX + 200)
                baseChannelX = (int)Math.Round((driverX + 200 + (channelSlot++ % 4) * 100) / (double)GridThou) * GridThou;
            else if (maxTargetX < driverX - 200)
                baseChannelX = (int)Math.Round((driverX - 200 - (channelSlot++ % 4) * 100) / (double)GridThou) * GridThou;
            else
            {
                // Place spine to the right of any IC body that spans the driver or target pins
                int rightMostTarget = resolved.Where(r => r.Ep.Direction == PinDirection.Output || r.Ep.XThou > driverX).Select(r => r.Ep.XThou).DefaultIfEmpty(driverX).Max();
                baseChannelX = (int)Math.Round((Math.Max(driverX, rightMostTarget) + 200 + (channelSlot++ % 4) * 100) / (double)GridThou) * GridThou;
            }

            // Sort fan-out targets by Y so spine junctions connect cleanly in monotonic order
            var orderedTargets = resolved.Skip(1).OrderBy(r => r.Ep.YThou).ToList();
            var chainNodes = new List<JunctionNode>();
            int numJuncs = resolved.Count - 2;
            for (int i = 0; i < numJuncs; i++)
            {
                int jx = baseChannelX;
                int jy = (i == 0)
                    ? orderedTargets[0].Ep.YThou
                    : orderedTargets[i].Ep.YThou;
                if (chainNodes.Count > 0 && jy == chainNodes[^1].YThou)
                    jy += 100;
                var jNode = new JunctionNode(nextJuncId++, net.Name, jx, jy, new List<string>());
                chainNodes.Add(jNode);
                junctions.Add(jNode);
            }

            AddWireToJunction(resolved[0].Key, resolved[0].Ep.XThou, resolved[0].Ep.YThou, chainNodes[0], net.Name, bodies, ref underBusSlot, ref nextWireId, wires);
            AddWireToJunction(orderedTargets[0].Key, orderedTargets[0].Ep.XThou, orderedTargets[0].Ep.YThou, chainNodes[0], net.Name, bodies, ref underBusSlot, ref nextWireId, wires);

            for (int i = 0; i < numJuncs - 1; i++)
            {
                var ja = chainNodes[i];
                var jb = chainNodes[i + 1];
                string wid = $"W{nextWireId++}";
                var pts = MakeManhattan(ja.XThou, ja.YThou, jb.XThou, jb.YThou, 0);
                wires.Add(new WireSegment(wid, net.Name, pts, $"JUNC:{ja.Id}", $"JUNC:{jb.Id}"));
                ja.WireIds.Add(wid);
                jb.WireIds.Add(wid);

                var rNext = orderedTargets[i + 1];
                AddWireToJunction(rNext.Key, rNext.Ep.XThou, rNext.Ep.YThou, jb, net.Name, bodies, ref underBusSlot, ref nextWireId, wires);
            }

            var rLast = orderedTargets[^1];
            AddWireToJunction(rLast.Key, rLast.Ep.XThou, rLast.Ep.YThou, chainNodes[^1], net.Name, bodies, ref underBusSlot, ref nextWireId, wires);
        }

        return new RouteResult(junctions, wires, terminals);
    }

    private static (TerminalStub Terminal, WireSegment Wire) MakeTerminalStub(
        PinEndpoint ep,
        string compKey,
        string netName,
        int terId,
        int terUid,
        string wireId,
        IReadOnlyList<PlacedComponent>? placedComponents,
        Dictionary<string, int> downCounterByRef)
    {
        // Infer pin outward direction relative to its component's pin bounding box
        int cx = ep.XThou;
        int cy = ep.YThou;
        var comp = placedComponents?.FirstOrDefault(c => string.Equals(c.Spec.Ref, ep.Ref, StringComparison.OrdinalIgnoreCase));
        if (comp is not null)
        {
            cx = (int)Math.Round(comp.Pins.Average(p => p.XThou));
            cy = (int)Math.Round(comp.Pins.Average(p => p.YThou));
        }

        int dx = ep.XThou - cx;
        int dy = ep.YThou - cy;
        bool isSinglePin = comp is not null && comp.Pins.Count == 1;
        bool isDownPin = !isSinglePin && ((Math.Abs(dy) > Math.Abs(dx) && dy < 0) || ep.PinName.Equals("R", StringComparison.OrdinalIgnoreCase) && comp?.Spec.LibraryPart == "74LS76" || comp?.Spec.LibraryPart.StartsWith("7SEG", StringComparison.OrdinalIgnoreCase) == true);
        bool isTopPin = !isSinglePin && !isDownPin && ((Math.Abs(dy) > Math.Abs(dx) && dy > 0) || (ep.PinName.Equals("S", StringComparison.OrdinalIgnoreCase) && comp?.Spec.LibraryPart == "74LS76"));
        bool isBotPwr = !isSinglePin && ep.Direction == PinDirection.Power && dy < 0;

        int terX, terY, lblX, lblY;
        uint flags;
        ushort justify;
        List<GridPoint> pts;

        if (isDownPin)
        {
            if (comp?.Spec.LibraryPart.StartsWith("7SEG", StringComparison.OrdinalIgnoreCase) == true)
            {
                var ordered = comp.Pins.OrderBy(p => p.XThou).ToList();
                int pos = ordered.FindIndex(p => p.PinIndex == ep.PinIndex);
                int minX = ordered[0].XThou;
                int maxX = ordered[^1].XThou;
                bool goLeft = pos < ordered.Count / 2;
                int drop = (pos == 0 || pos == ordered.Count - 1) ? 100 : 300;
                terY = ep.YThou - drop;
                if (goLeft)
                {
                    terX = minX - 200;
                    flags = 0x00000;
                    lblX = terX - 150;
                    lblY = terY;
                    justify = 0x0008;
                }
                else
                {
                    terX = maxX + 200;
                    flags = 0x10000;
                    lblX = terX + 150;
                    lblY = terY;
                    justify = 0x0008;
                }
                pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(ep.XThou, terY), new(terX, terY) };
            }
            else
            {
                terX = ep.XThou + 100;
                terY = ep.YThou - 100;
                flags = 0x10000;
                lblX = terX + 150;
                lblY = terY;
                justify = 0x0008;
                pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(ep.XThou, terY), new(terX, terY) };
            }
        }
        else if (isTopPin)
        {
            terX = ep.XThou + 100;
            terY = ep.YThou + 100;
            flags = 0x10000;
            lblX = terX + 150;
            lblY = terY;
            justify = 0x0008;
            pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(ep.XThou, terY), new(terX, terY) };
        }
        else if (isBotPwr)
        {
            terX = ep.XThou + 100;
            terY = ep.YThou - 100;
            flags = 0x10000;
            lblX = terX + 150;
            lblY = terY;
            justify = 0x0008;
            pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(ep.XThou, terY), new(terX, terY) };
        }
        else if (ep.Direction == PinDirection.Output)
        {
            terX = ep.XThou + 200;
            terY = ep.YThou;
            flags = 0x10000;
            lblX = terX + 150;
            lblY = terY;
            justify = 0x0008;
            pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(terX, terY) };
        }
        else
        {
            terX = ep.XThou - 200;
            terY = ep.YThou;
            flags = 0x00000;
            lblX = terX - 150;
            lblY = terY;
            justify = 0x0008;
            pts = new List<GridPoint> { new(ep.XThou, ep.YThou), new(terX, terY) };
        }

        var ter = new TerminalStub(terId, terUid, netName, compKey, terX, terY, flags, lblX, lblY, justify, wireId);
        var wire = new WireSegment(wireId, netName, pts, compKey, $"TER:{terId}");
        return (ter, wire);
    }

    private static List<BodyBox> BuildBodyBoxes(IReadOnlyList<PlacedComponent>? placedComponents)
    {
        var list = new List<BodyBox>();
        if (placedComponents is null) return list;
        foreach (var c in placedComponents)
        {
            if (c.IsPrimitiveStyle) continue;
            var sig = c.Pins.Where(p => p.Direction != PinDirection.Power).ToList();
            if (sig.Count < 4) continue;
            int minX = sig.Min(p => p.XThou) + 150;
            int maxX = sig.Max(p => p.XThou) - 150;
            int minY = sig.Min(p => p.YThou) - 100;
            int maxY = sig.Max(p => p.YThou) + 100;
            if (maxX > minX)
                list.Add(new BodyBox(c.Spec.Ref, minX, maxX, minY, maxY));
        }
        return list;
    }

    private static BodyBox? FindBlockingBox(int ax, int ay, int bx, int by, List<BodyBox> bodies)
    {
        int xLo = Math.Min(ax, bx);
        int xHi = Math.Max(ax, bx);
        foreach (var box in bodies)
        {
            if (xLo < box.MinX && xHi > box.MaxX)
            {
                if ((ay >= box.MinY && ay <= box.MaxY) || (by >= box.MinY && by <= box.MaxY))
                    return box;
            }
        }
        return null;
    }

    private static void AddWireToJunction(
        string compKey,
        int px,
        int py,
        JunctionNode junc,
        string netName,
        List<BodyBox> bodies,
        ref int underBusSlot,
        ref int nextWireId,
        List<WireSegment> wires)
    {
        string wid = $"W{nextWireId++}";
        List<GridPoint> pts;
        var blocker = FindBlockingBox(px, py, junc.XThou, junc.YThou, bodies);
        if (blocker.HasValue)
        {
            int busY = blocker.Value.MinY - 300 - (underBusSlot++ % 4) * 100;
            int outX = px < junc.XThou ? px - 100 : px + 100;
            pts = DeduplicateCollinear(new List<GridPoint>
            {
                new(px, py),
                new(outX, py),
                new(outX, busY),
                new(junc.XThou, busY),
                new(junc.XThou, junc.YThou)
            });
        }
        else
        {
            pts = MakeManhattan(px, py, junc.XThou, junc.YThou, 0);
        }
        wires.Add(new WireSegment(wid, netName, pts, compKey, $"JUNC:{junc.Id}"));
        junc.WireIds.Add(wid);
    }

    private static List<GridPoint> MakeManhattan(int ax, int ay, int bx, int by, int chanOffset)
    {
        var pts = new List<GridPoint> { new(ax, ay) };
        if (ax == bx && ay == by)
        {
            pts.Add(new(bx, by));
            return pts;
        }
        if (ax != bx && ay != by)
        {
            if (chanOffset == 0)
            {
                // Horizontal out from pin first, then vertical into junction/pin
                pts.Add(new(bx, ay));
            }
            else
            {
                int midX = (int)Math.Round(((ax + bx) / 2.0 + chanOffset) / GridThou) * GridThou;
                if (midX != ax && midX != bx)
                {
                    pts.Add(new(midX, ay));
                    pts.Add(new(midX, by));
                }
                else
                {
                    pts.Add(new(bx, ay));
                }
            }
        }
        pts.Add(new(bx, by));
        return DeduplicateCollinear(pts);
    }

    private static List<GridPoint> DeduplicateCollinear(List<GridPoint> pts)
    {
        if (pts.Count <= 2) return pts;
        var clean = new List<GridPoint> { pts[0] };
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var prev = clean[^1];
            var cur = pts[i];
            var next = pts[i + 1];
            if (prev == cur) continue;
            bool sameX = prev.X == cur.X && cur.X == next.X;
            bool sameY = prev.Y == cur.Y && cur.Y == next.Y;
            if (!sameX && !sameY)
                clean.Add(cur);
        }
        if (clean[^1] != pts[^1])
            clean.Add(pts[^1]);
        return clean;
    }
}
