using ProteusAutoEngine.Model;

namespace ProteusAutoEngine.Routing;

/// <summary>
/// Collision-free rectilinear Steiner-tree orthogonal router on the 100-thou schematic grid.
/// Guarantees zero colinear overlaps between different nets, zero crossings through IC bodies,
/// exact pin-tip attachment (including staggered off-grid 7SEG-BCD pins), and T/cross junctions
/// with at most 4 wire slots per Proteus 0x01 record.
/// </summary>
public static class SteinerGridRouter
{
    private const int G = 100; // 100 thou grid step

    private readonly record struct Cell(int X, int Y);
    private readonly record struct Edge(Cell A, Cell B)
    {
        public static Edge Canon(Cell p, Cell q)
            => (p.X < q.X || (p.X == q.X && p.Y < q.Y)) ? new Edge(p, q) : new Edge(q, p);
    }

    private sealed class PinPlan
    {
        public required string CompKey { get; init; }
        public required string NetName { get; init; }
        public required PinEndpoint Ep { get; init; }
        public required List<GridPoint> EscapePoly { get; init; } // [pinTip .. gridAnchor]
        public required Cell Anchor { get; init; }
        public required List<Cell> EscapeCells { get; init; } // reserved exclusively for this pin's net
    }

    public static RouteResult RouteAll(
        CircuitSpec spec,
        IReadOnlyDictionary<string, List<PinEndpoint>> pinMap,
        IReadOnlyList<PlacedComponent> placedComponents,
        int startTerminalUid = 100)
    {
        // Route any explicit useLabels nets via fixed OrthogonalRouter $TERDEFAULT stubs
        var labelNets = spec.Nets.Where(n => n.UseLabels == true).ToList();
        var wireNets = spec.Nets.Where(n => n.UseLabels != true).ToList();

        var terminals = new List<TerminalStub>();
        var wires = new List<WireSegment>();
        var junctions = new List<JunctionNode>();
        int nextJuncId = 1;
        int nextWireId = 1;

        if (labelNets.Count > 0)
        {
            var labelSpec = spec with { Nets = labelNets };
            var labelRes = OrthogonalRouter.RouteAll(labelSpec, pinMap, placedComponents, startTerminalUid);
            terminals.AddRange(labelRes.Terminals);
            wires.AddRange(labelRes.Wires);
            nextWireId = wires.Count + 1;
        }

        if (wireNets.Count == 0)
            return new RouteResult(junctions, wires, terminals);

        // 1. Determine sheet bounds from placed components with generous routing margins
        int allMinX = placedComponents.SelectMany(c => c.Pins.Select(p => p.XThou).Append(c.XThou)).Min();
        int allMaxX = placedComponents.SelectMany(c => c.Pins.Select(p => p.XThou).Append(c.XThou)).Max();
        int allMinY = placedComponents.SelectMany(c => c.Pins.Select(p => p.YThou).Append(c.YThou)).Min();
        int allMaxY = placedComponents.SelectMany(c => c.Pins.Select(p => p.YThou).Append(c.YThou)).Max();

        int boundMinX = FloorG(allMinX - 1000);
        int boundMaxX = CeilG(allMaxX + 1800);
        int boundMinY = FloorG(allMinY - 1000);
        int boundMaxY = CeilG(allMaxY + 800);

        // Keep strictly inside Proteus A3 portrait usable frame when sheet fits within A3
        if (boundMinX >= -7300 && boundMaxX <= 7300 && boundMinY >= -10200 && boundMaxY <= 10200)
        {
            boundMinX = Math.Max(boundMinX, -7100);
            boundMaxX = Math.Min(boundMaxX, 7100);
            boundMinY = Math.Max(boundMinY, -10000);
            boundMaxY = Math.Min(boundMaxY, 10000);
        }

        // 2. Build obstacle cell set covering all component bodies (100-thou clearance around symbols)
        var blockedCells = new HashSet<Cell>();
        foreach (var comp in placedComponents)
            AddComponentBodyObstacles(comp, blockedCells);

        // 3. Build escape polylines for every referenced pin (brings off-grid pins like 7SEG-BCD onto 100-thou grid)
        var pinPlansByNet = new Dictionary<string, List<PinPlan>>(StringComparer.Ordinal);
        var cellOwnerPinNet = new Dictionary<Cell, string>();
        var reservedEscapeEdges = new Dictionary<Edge, string>();
        var pinAnchorCells = new HashSet<Cell>();

        foreach (var net in wireNets)
        {
            var plans = new List<PinPlan>();
            foreach (var pr in net.Pins)
            {
                var ep = NetlistValidator.ResolvePin(pinMap[pr.Ref], pr.Pin)
                         ?? throw new InvalidOperationException($"Pin '{pr.Pin}' tidak ditemukan di '{pr.Ref}'.");
                var comp = placedComponents.First(c => string.Equals(c.Spec.Ref, pr.Ref, StringComparison.OrdinalIgnoreCase));
                var plan = BuildPinPlan(comp, ep, $"COMP:{pr.Ref}:{ep.PinIndex}", net.Name, blockedCells);
                plans.Add(plan);

                pinAnchorCells.Add(plan.EscapeCells[0]); // exact pin tip: keep degree == 1
                foreach (var ec in plan.EscapeCells)
                {
                    blockedCells.Remove(ec); // pin escape itself must be routable for its own net
                    cellOwnerPinNet[ec] = net.Name;
                }
                for (int i = 0; i + 1 < plan.EscapeCells.Count; i++)
                {
                    var e = Edge.Canon(plan.EscapeCells[i], plan.EscapeCells[i + 1]);
                    reservedEscapeEdges[e] = net.Name;
                }
            }
            pinPlansByNet[net.Name] = plans;
        }

        // 4. Route order: short local signal nets first, then ripple/display nets, then long high-fanout reset/power buses
        var orderedNets = wireNets
            .OrderBy(n => n.Pins.Count >= 12 ? 3 : n.Name.StartsWith("R_", StringComparison.OrdinalIgnoreCase) ? 2 : n.Name.StartsWith("DET", StringComparison.OrdinalIgnoreCase) ? 2 : 0)
            .ThenBy(n =>
            {
                var ps = pinPlansByNet[n.Name];
                int spanX = ps.Max(p => p.Anchor.X) - ps.Min(p => p.Anchor.X);
                int spanY = ps.Max(p => p.Anchor.Y) - ps.Min(p => p.Anchor.Y);
                return spanX + spanY + ps.Count * 150;
            })
            .ToList();

        // Global edge ownership & per-cell net occupancy for perpendicular crossings
        var edgeOwner = new Dictionary<Edge, string>(reservedEscapeEdges);
        var cellNetH = new Dictionary<Cell, string>(); // horizontal wire occupies cell
        var cellNetV = new Dictionary<Cell, string>(); // vertical wire occupies cell

        // Pre-seed occupancy with reserved escape edges
        foreach (var (edge, nName) in reservedEscapeEdges)
            MarkEdge(edge, nName, edgeOwner, cellNetH, cellNetV);

        var netEdges = new Dictionary<string, HashSet<Edge>>(StringComparer.Ordinal);
        var netNodes = new Dictionary<string, HashSet<Cell>>(StringComparer.Ordinal);

        // Pre-create initial component-degree seed map so no net routes through another net's pin escape
        foreach (var net in orderedNets)
        {
            var edges = new HashSet<Edge>();
            var nodes = new HashSet<Cell>();
            var plans = pinPlansByNet[net.Name];

            foreach (var p in plans)
            {
                nodes.Add(p.Anchor);
                for (int i = 0; i + 1 < p.EscapeCells.Count; i++)
                {
                    var e = Edge.Canon(p.EscapeCells[i], p.EscapeCells[i + 1]);
                    edges.Add(e);
                    nodes.Add(p.EscapeCells[i]);
                    nodes.Add(p.EscapeCells[i + 1]);
                }
            }

            // Connect pins incrementally to the growing Steiner tree using multi-source A*
            var connected = new HashSet<Cell> { plans[0].Anchor };
            var adjCount = new Dictionary<Cell, int>();
            foreach (var e in edges)
            {
                adjCount[e.A] = adjCount.GetValueOrDefault(e.A) + 1;
                adjCount[e.B] = adjCount.GetValueOrDefault(e.B) + 1;
            }

            // Seed connected tree with all escape cells of pin 0
            foreach (var c in plans[0].EscapeCells) connected.Add(c);

            // Order remaining pins nearest-first to pin 0 for cleaner local branching
            var remaining = plans.Skip(1).ToList();
            while (remaining.Count > 0)
            {
                // Pick the remaining pin closest (Manhattan) to the current connected set
                int bestIdx = 0;
                int bestDist = int.MaxValue;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var a = remaining[i].Anchor;
                    int d = connected.Min(c => Math.Abs(c.X - a.X) + Math.Abs(c.Y - a.Y));
                    if (d < bestDist) { bestDist = d; bestIdx = i; }
                }

                var targetPlan = remaining[bestIdx];
                remaining.RemoveAt(bestIdx);

                if (connected.Contains(targetPlan.Anchor))
                    continue;

                var path = FindSteinerPath(
                    net.Name,
                    targetPlan.Anchor,
                    connected,
                    adjCount,
                    pinAnchorCells,
                    cellOwnerPinNet,
                    blockedCells,
                    edgeOwner,
                    cellNetH,
                    cellNetV,
                    boundMinX, boundMaxX, boundMinY, boundMaxY,
                    allowTight: false);

                if (path is null)
                {
                    path = FindSteinerPath(
                        net.Name,
                        targetPlan.Anchor,
                        connected,
                        adjCount,
                        pinAnchorCells,
                        cellOwnerPinNet,
                        blockedCells,
                        edgeOwner,
                        cellNetH,
                        cellNetV,
                        boundMinX - 800, boundMaxX + 800, boundMinY - 800, boundMaxY + 800,
                        allowTight: true);
                }

                if (path is null)
                    throw new InvalidOperationException($"SteinerGridRouter gagal merute net '{net.Name}' dari pin '{targetPlan.Ep.Ref}.{targetPlan.Ep.PinName}'.");

                for (int i = 0; i + 1 < path.Count; i++)
                {
                    var e = Edge.Canon(path[i], path[i + 1]);
                    if (edges.Add(e))
                    {
                        MarkEdge(e, net.Name, edgeOwner, cellNetH, cellNetV);
                        adjCount[e.A] = adjCount.GetValueOrDefault(e.A) + 1;
                        adjCount[e.B] = adjCount.GetValueOrDefault(e.B) + 1;
                    }
                    nodes.Add(path[i]);
                    nodes.Add(path[i + 1]);
                    connected.Add(path[i]);
                    connected.Add(path[i + 1]);
                }

                foreach (var c in targetPlan.EscapeCells)
                    connected.Add(c);
            }

            netEdges[net.Name] = edges;
            netNodes[net.Name] = nodes;
        }

        // 5. Convert each net's unit-edge graph into Proteus Junctions (0x01) + merged orthogonal WireSegments (0x00)
        foreach (var net in orderedNets)
        {
            var edges = netEdges[net.Name];
            var plans = pinPlansByNet[net.Name];

            // Build adjacency list over grid cells for this net
            var adj = new Dictionary<Cell, List<Cell>>();
            void AddAdj(Cell a, Cell b)
            {
                if (!adj.TryGetValue(a, out var la)) adj[a] = la = new List<Cell>();
                if (!la.Contains(b)) la.Add(b);
            }
            foreach (var e in edges) { AddAdj(e.A, e.B); AddAdj(e.B, e.A); }

            // Map escape root cell (last cell of EscapePoly on grid) to its CompKey and exact PinTip prefix
            // Note: for off-grid pins (e.g. 7SEG-BCD), EscapePoly starts at off-grid tip and ends at grid Anchor.
            // For on-grid pins, EscapePoly[0] is pin tip itself (already in adj with degree 1).
            var pinByGridCell = new Dictionary<Cell, PinPlan>();
            foreach (var p in plans)
                pinByGridCell[p.EscapeCells[0]] = p;

            // Remove any degree-0 stray pins? Shouldn't happen.
            // Terminal graph nodes: pins (degree 1 or attached prefix) + junctions (degree >= 3)
            var nodeKey = new Dictionary<Cell, string>();
            var juncByCell = new Dictionary<Cell, JunctionNode>();

            foreach (var p in plans)
            {
                var startCell = p.EscapeCells[0];
                nodeKey[startCell] = p.CompKey;
            }

            foreach (var (cell, nbrs) in adj)
            {
                if (nodeKey.ContainsKey(cell)) continue;
                if (nbrs.Count >= 3)
                {
                    if (nbrs.Count > 4)
                        throw new InvalidOperationException($"Junction net '{net.Name}' @ ({cell.X},{cell.Y}) memiliki {nbrs.Count} cabang (>4).");
                    var jn = new JunctionNode(nextJuncId++, net.Name, cell.X, cell.Y, new List<string>());
                    junctions.Add(jn);
                    juncByCell[cell] = jn;
                    nodeKey[cell] = $"JUNC:{jn.Id}";
                }
            }

            // Trace maximal non-branching chains between terminal nodes (COMP / JUNC)
            var visitedEdges = new HashSet<Edge>();
            foreach (var (startCell, startKey) in nodeKey)
            {
                if (!adj.TryGetValue(startCell, out var nbrs)) continue;
                foreach (var next0 in nbrs)
                {
                    var e0 = Edge.Canon(startCell, next0);
                    if (!visitedEdges.Add(e0)) continue;

                    var chain = new List<Cell> { startCell, next0 };
                    var prev = startCell;
                    var curr = next0;
                    while (!nodeKey.ContainsKey(curr))
                    {
                        var nextList = adj[curr];
                        var nxt = nextList.FirstOrDefault(x => x != prev);
                        if (nextList.Count < 2) break; // safety guard
                        var en = Edge.Canon(curr, nxt);
                        if (!visitedEdges.Add(en)) break;
                        chain.Add(nxt);
                        prev = curr;
                        curr = nxt;
                    }

                    if (!nodeKey.TryGetValue(curr, out var endKey))
                        continue;

                    // Assemble exact polyline (prepending off-grid pin escape prefix if endpoint is a pin)
                    var pts = chain.Select(c => new GridPoint(c.X, c.Y)).ToList();
                    if (pinByGridCell.TryGetValue(startCell, out var pStart) && pStart.EscapePoly.Count > 1)
                    {
                        var prefix = pStart.EscapePoly.Take(pStart.EscapePoly.Count - 1).ToList();
                        if (prefix[^1] != pts[0] && (prefix[^1].X == pts[0].X || prefix[^1].Y == pts[0].Y))
                            pts.InsertRange(0, prefix);
                        else
                        {
                            // Exact replacement of grid start with full off-grid escape polyline
                            pts.RemoveAt(0);
                            pts.InsertRange(0, pStart.EscapePoly);
                        }
                    }
                    if (pinByGridCell.TryGetValue(curr, out var pEnd) && pEnd.EscapePoly.Count > 1)
                    {
                        pts.RemoveAt(pts.Count - 1);
                        pts.AddRange(pEnd.EscapePoly.AsEnumerable().Reverse());
                    }

                    pts = DeduplicateCollinear(pts);
                    string wid = $"W{nextWireId++}";
                    wires.Add(new WireSegment(wid, net.Name, pts, startKey, endKey));

                    if (juncByCell.TryGetValue(startCell, out var ja)) ja.WireIds.Add(wid);
                    if (juncByCell.TryGetValue(curr, out var jb)) jb.WireIds.Add(wid);
                }
            }
        }

        return new RouteResult(junctions, wires, terminals);
    }

    private static List<Cell>? FindSteinerPath(
        string netName,
        Cell start,
        HashSet<Cell> goals,
        Dictionary<Cell, int> adjCount,
        HashSet<Cell> pinAnchorCells,
        Dictionary<Cell, string> cellOwnerPinNet,
        HashSet<Cell> blockedCells,
        Dictionary<Edge, string> edgeOwner,
        Dictionary<Cell, string> cellNetH,
        Dictionary<Cell, string> cellNetV,
        int minX, int maxX, int minY, int maxY,
        bool allowTight)
    {
        // State = (Cell, incomingDir: 0=none, 1=H, 2=V)
        // Heuristic: min Manhattan distance to any goal cell (fast approximate via goal bounding box)
        int gMinX = goals.Min(g => g.X), gMaxX = goals.Max(g => g.X);
        int gMinY = goals.Min(g => g.Y), gMaxY = goals.Max(g => g.Y);

        int Heur(Cell c)
        {
            int dx = c.X < gMinX ? gMinX - c.X : c.X > gMaxX ? c.X - gMaxX : 0;
            int dy = c.Y < gMinY ? gMinY - c.Y : c.Y > gMaxY ? c.Y - gMaxY : 0;
            return (dx + dy) / G * 2;
        }

        var pq = new PriorityQueue<(Cell C, int Dir), int>();
        var gCost = new Dictionary<(Cell C, int Dir), int>();
        var parent = new Dictionary<(Cell C, int Dir), (Cell C, int Dir)>();

        pq.Enqueue((start, 0), Heur(start));
        gCost[(start, 0)] = 0;

        ReadOnlySpan<(int Dx, int Dy, int Dir)> dirs =
        [
            (G, 0, 1), (-G, 0, 1),
            (0, G, 2), (0, -G, 2)
        ];

        int expanded = 0;
        const int maxExpand = 120000;

        while (pq.Count > 0 && expanded++ < maxExpand)
        {
            var cur = pq.Dequeue();
            int curG = gCost[cur];

            if (goals.Contains(cur.C) && cur.C != start)
            {
                // Verify attaching here won't exceed 4 slots on a junction or connect directly to a pin cell
                if (adjCount.GetValueOrDefault(cur.C) >= 4) continue;
                var rev = new List<Cell> { cur.C };
                var st = cur;
                while (parent.TryGetValue(st, out var pr))
                {
                    rev.Add(pr.C);
                    st = pr;
                }
                rev.Reverse();
                return rev;
            }

            foreach (var (dx, dy, nDir) in dirs)
            {
                var nxt = new Cell(cur.C.X + dx, cur.C.Y + dy);
                if (nxt.X < minX || nxt.X > maxX || nxt.Y < minY || nxt.Y > maxY) continue;

                // Never step into another net's pin escape cell or IC body
                if (cellOwnerPinNet.TryGetValue(nxt, out var ownPinNet) && !string.Equals(ownPinNet, netName, StringComparison.Ordinal))
                    continue;
                if (blockedCells.Contains(nxt) && !goals.Contains(nxt))
                    continue;

                // Do not allow routing straight through a 7SEG-BCD pin anchor cell
                var edge = Edge.Canon(cur.C, nxt);
                if (edgeOwner.TryGetValue(edge, out var eo))
                {
                    if (!string.Equals(eo, netName, StringComparison.Ordinal))
                        continue; // strict: zero colinear overlap between different nets!
                }

                // Prevent two different nets from bending onto the exact same corner cell (only straight perpendicular crossing!)
                bool curIsSameH = cellNetH.TryGetValue(cur.C, out var ch) && ch == netName;
                bool curIsSameV = cellNetV.TryGetValue(cur.C, out var cv) && cv == netName;
                if (cur.Dir != 0 && cur.Dir != nDir)
                {
                    // Turning at cur.C: disallowed if another net occupies cur.C orthogonally (would look like a T-junction/short!)
                    if (cellNetH.TryGetValue(cur.C, out var oh) && oh != netName) continue;
                    if (cellNetV.TryGetValue(cur.C, out var ov) && ov != netName) continue;
                }

                // Entering nxt along nDir: disallow same-axis occupancy by another net (no colinear merge!)
                if (nDir == 1 && cellNetH.TryGetValue(nxt, out var nh) && nh != netName) continue;
                if (nDir == 2 && cellNetV.TryGetValue(nxt, out var nv) && nv != netName) continue;

                // If nxt is occupied by ANOTHER net on the perpendicular axis, we may ONLY pass straight through (never terminate or bend there)
                bool crossingOther = (nDir == 1 && cellNetV.TryGetValue(nxt, out var ov2) && ov2 != netName)
                                  || (nDir == 2 && cellNetH.TryGetValue(nxt, out var oh2) && oh2 != netName);
                if (crossingOther && goals.Contains(nxt)) continue;

                // Never attach mid-wire onto an actual pin tip (Proteus pins take 1 wirePtr!)
                if (pinAnchorCells.Contains(nxt)) continue;

                // Prevent creating a 5-way junction on our own net
                if (goals.Contains(nxt) && adjCount.GetValueOrDefault(nxt) >= 3 && !edgeOwner.ContainsKey(edge))
                    continue;

                // Cost model
                int stepCost = 2; // base move
                if (edgeOwner.TryGetValue(edge, out var eSame) && eSame == netName) stepCost = 0; // reusing own trunk is free!
                if (cur.Dir != 0 && cur.Dir != nDir) stepCost += 12; // minimize bends
                if (crossingOther) stepCost += 18; // avoid unnecessary perpendicular crossings

                // Gentle spacing preference away from parallel wires of other nets
                if (!allowTight && !crossingOther)
                {
                    if (nDir == 1)
                    {
                        if (cellNetH.TryGetValue(new Cell(nxt.X, nxt.Y + G), out var a1) && a1 != netName) stepCost += 1;
                        if (cellNetH.TryGetValue(new Cell(nxt.X, nxt.Y - G), out var a2) && a2 != netName) stepCost += 1;
                    }
                    else
                    {
                        if (cellNetV.TryGetValue(new Cell(nxt.X + G, nxt.Y), out var a1) && a1 != netName) stepCost += 1;
                        if (cellNetV.TryGetValue(new Cell(nxt.X - G, nxt.Y), out var a2) && a2 != netName) stepCost += 1;
                    }
                }

                // Encourage staying on row/bus tracks cleanly (slight bias)
                if (curIsSameH && nDir == 1) stepCost = Math.Max(0, stepCost - 1);
                if (curIsSameV && nDir == 2) stepCost = Math.Max(0, stepCost - 1);

                int newG = curG + stepCost;
                var nState = (nxt, nDir);
                if (!gCost.TryGetValue(nState, out int prevG) || newG < prevG)
                {
                    gCost[nState] = newG;
                    parent[nState] = cur;
                    pq.Enqueue(nState, newG + Heur(nxt));
                }
            }
        }

        return null;
    }

    private static PinPlan BuildPinPlan(
        PlacedComponent comp,
        PinEndpoint ep,
        string compKey,
        string netName,
        HashSet<Cell> blocked)
    {
        string part = comp.Spec.LibraryPart;

        // Special case: 7SEG-BCD has 4 downward pins at +100, +250, +400, +550 and Y = anchor - 1050 (off 100-thou grid!)
        if (part.StartsWith("7SEG", StringComparison.OrdinalIgnoreCase))
        {
            var ordered = comp.Pins.OrderBy(p => p.XThou).ToList();
            int idx = ordered.FindIndex(p => p.PinIndex == ep.PinIndex); // 0=D3, 1=D2, 2=D1, 3=D0
            // Stagger drops so each pin lands on its own 100-thou Y row and snaps cleanly to X % 100 == 0
            int snapY = FloorG(ep.YThou) - 100 - idx * 100;
            int snapX = ep.XThou % G == 0 ? ep.XThou : ep.XThou + (idx < 2 ? -50 : 50);

            var poly = new List<GridPoint> { new(ep.XThou, ep.YThou), new(ep.XThou, snapY) };
            if (snapX != ep.XThou) poly.Add(new(snapX, snapY));
            var snapAnchor = new Cell(snapX, snapY);
            // Keep drop lane clear from body obstacle; mark top pin row blocked to avoid horizontal cuts right under display
            blocked.Add(new Cell(snapX, FloorG(ep.YThou)));
            return new PinPlan
            {
                CompKey = compKey, NetName = netName, Ep = ep,
                EscapePoly = poly, Anchor = snapAnchor, EscapeCells = new List<Cell> { snapAnchor }
            };
        }

        // Standard on-grid pins: 1-cell escape strictly outward from pin tip
        int ex = ep.XThou, ey = ep.YThou;
        int dx = 0, dy = 0;

        if (comp.Pins.Count == 1)
        {
            dx = ep.Direction == PinDirection.Output ? G : -G;
        }
        else if (part.Equals("74LS76", StringComparison.OrdinalIgnoreCase) && ep.PinName.Equals("S", StringComparison.OrdinalIgnoreCase))
        {
            dy = G;
        }
        else if (part.Equals("74LS76", StringComparison.OrdinalIgnoreCase) && ep.PinName.Equals("R", StringComparison.OrdinalIgnoreCase))
        {
            dy = -G;
        }
        else
        {
            int cx = (int)Math.Round(comp.Pins.Average(p => p.XThou));
            int cy = (int)Math.Round(comp.Pins.Average(p => p.YThou));
            if (Math.Abs(ep.XThou - cx) >= Math.Abs(ep.YThou - cy))
                dx = ep.XThou >= cx ? G : -G;
            else
                dy = ep.YThou >= cy ? G : -G;
        }

        // Clamp off-grid pin escape to stay aligned on 100-thou grid
        int gridTipX = RoundG(ep.XThou);
        int gridTipY = RoundG(ep.YThou);
        var tipCell = new Cell(gridTipX, gridTipY);
        var escCell = new Cell(gridTipX + dx, gridTipY + dy);
        // Ensure tipCell is removed from blockedCells after AddComponentBodyObstacles
        blocked.Remove(tipCell);
        blocked.Remove(escCell);

        // Build exact EscapePoly starting from tip -> escape cell
        var escapePoly = new List<GridPoint>
        {
            new(ep.XThou, ep.YThou),
            new(escCell.X, escCell.Y)
        };

        return new PinPlan
        {
            CompKey = compKey,
            NetName = netName,
            Ep = ep,
            EscapePoly = escapePoly,
            Anchor = escCell,
            EscapeCells = new List<Cell> { tipCell, escCell }
        };
    }

    private static void AddComponentBodyObstacles(PlacedComponent comp, HashSet<Cell> blocked)
    {
        if (comp.Pins.Count == 1)
        {
            // Small symbol body keepout behind the single pin
            var p = comp.Pins[0];
            int bx = RoundG(p.XThou) + (p.Direction == PinDirection.Output ? -G : G);
            for (int x = bx - G; x <= bx + G; x += G)
                for (int y = RoundG(p.YThou) - G; y <= RoundG(p.YThou) + G; y += G)
                    blocked.Add(new Cell(x, y));
            return;
        }

        var sig = comp.Pins.Where(p => p.Direction != PinDirection.Power).ToList();
        if (sig.Count == 0) sig = comp.Pins;

        int minX, maxX, minY, maxY;
        if (comp.Spec.LibraryPart.StartsWith("7SEG", StringComparison.OrdinalIgnoreCase))
        {
            minX = FloorG(sig.Min(p => p.XThou) - 100);
            maxX = CeilG(sig.Max(p => p.XThou) + 100);
            minY = FloorG(sig.Min(p => p.YThou) + 100);
            maxY = CeilG(comp.YThou + 100);
        }
        else if (comp.Spec.LibraryPart.Equals("74LS76", StringComparison.OrdinalIgnoreCase))
        {
            minX = RoundG(comp.XThou - 100);
            maxX = RoundG(comp.XThou + 700);
            minY = RoundG(comp.YThou - 700);
            maxY = RoundG(comp.YThou + 100);
        }
        else
        {
            // General IC/Gate body bbox inset by 100 thou from horizontal pins (leaving pin tips free)
            minX = FloorG(sig.Min(p => p.XThou) + 100);
            maxX = CeilG(sig.Max(p => p.XThou) - 100);
            minY = FloorG(sig.Min(p => p.YThou) - 100);
            maxY = CeilG(sig.Max(p => p.YThou) + 100);
        }

        for (int x = minX; x <= maxX; x += G)
            for (int y = minY; y <= maxY; y += G)
                blocked.Add(new Cell(x, y));
    }

    private static void MarkEdge(
        Edge e, string netName,
        Dictionary<Edge, string> edgeOwner,
        Dictionary<Cell, string> cellNetH,
        Dictionary<Cell, string> cellNetV)
    {
        edgeOwner[e] = netName;
        if (e.A.Y == e.B.Y)
        {
            cellNetH[e.A] = netName;
            cellNetH[e.B] = netName;
        }
        else
        {
            cellNetV[e.A] = netName;
            cellNetV[e.B] = netName;
        }
    }

    private static List<GridPoint> DeduplicateCollinear(List<GridPoint> raw)
    {
        var list = new List<GridPoint>();
        foreach (var p in raw)
        {
            if (list.Count > 0 && list[^1] == p) continue;
            list.Add(p);
            while (list.Count >= 3)
            {
                var a = list[^3];
                var b = list[^2];
                var c = list[^1];
                if ((a.X == b.X && b.X == c.X) || (a.Y == b.Y && b.Y == c.Y))
                    list.RemoveAt(list.Count - 2);
                else break;
            }
        }
        return list;
    }

    private static int RoundG(int v) => (int)Math.Round(v / (double)G) * G;
    private static int FloorG(int v) => (int)Math.Floor(v / (double)G) * G;
    private static int CeilG(int v) => (int)Math.Ceiling(v / (double)G) * G;
}
