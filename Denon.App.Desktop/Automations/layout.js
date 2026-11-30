// Tidy up for the automation editor: lays a graph out left to right with ELK's layered algorithm (vendor/elk.bundled.js,
// elkjs 0.12.1, EPL-2.0; loaded on the first Tidy up). Pure: it takes boxes and ports measured by the editor and returns
// positions, so it can be tried on its own.
"use strict";

(function () {
  /**
   * The ELK graph for one automation.
   * nodes: [{ id, w, h, inPort: { x, y } | null, outPorts: [{ port, x, y }] }] with port points relative to the node's
   *   top-left, in the order the editor wants them kept (top to bottom first: ELK keeps the model order where it can).
   * edges: [{ from, port, to }]. links: [{ from, to }], a check a group asks, drawn from the check's right middle to the
   *   group's input (not an edge, but it should sit left of its group all the same).
   */
  function elkGraph(nodes, edges, links) {
    const key = new Map(nodes.map((n, i) => [n.id, `n${i}`]));
    const byId = new Map(nodes.map((n) => [n.id, n]));
    const children = nodes.map((n) => {
      const k = key.get(n.id);
      const ports = [];
      if (n.inPort) ports.push({ id: `${k}.in`, x: n.inPort.x, y: n.inPort.y, width: 0, height: 0, layoutOptions: { "elk.port.side": "WEST" } });
      n.outPorts.forEach((p, j) =>
        ports.push({ id: `${k}.o${j}`, x: p.x, y: p.y, width: 0, height: 0, layoutOptions: { "elk.port.side": "EAST" } }),
      );
      ports.push({ id: `${k}.link`, x: n.w, y: n.h / 2, width: 0, height: 0, layoutOptions: { "elk.port.side": "EAST" } });
      return { id: k, width: n.w, height: n.h, ports, layoutOptions: { "elk.portConstraints": "FIXED_POS" } };
    });

    const elkEdges = [];
    for (const e of edges) {
      const from = byId.get(e.from);
      const to = byId.get(e.to);
      const j = from?.outPorts.findIndex((p) => p.port === e.port) ?? -1;
      if (!from || !to?.inPort || j < 0) continue;
      elkEdges.push({ id: `e${elkEdges.length}`, sources: [`${key.get(from.id)}.o${j}`], targets: [`${key.get(to.id)}.in`] });
    }
    for (const l of links) {
      const to = byId.get(l.to);
      if (!key.has(l.from) || !to?.inPort || l.from === l.to) continue;
      elkEdges.push({ id: `e${elkEdges.length}`, sources: [`${key.get(l.from)}.link`], targets: [`${key.get(to.id)}.in`] });
    }

    return {
      id: "root",
      layoutOptions: {
        "elk.algorithm": "layered",
        "elk.direction": "RIGHT",
        "elk.spacing.nodeNode": "32",
        "elk.layered.spacing.nodeNodeBetweenLayers": "72",
        "elk.layered.spacing.edgeNodeBetweenLayers": "24",
        "elk.layered.considerModelOrder.strategy": "NODES_AND_EDGES",
        "elk.layered.nodePlacement.strategy": "BRANDES_KOEPF",
        "elk.separateConnectedComponents": "true",
        "elk.spacing.componentComponent": "56",
        "elk.padding": "[top=0,left=0,bottom=0,right=0]",
      },
      children,
      edges: elkEdges,
    };
  }

  /** Each node's new top-left from ELK's answer, moved so the laid-out graph starts at `origin`. */
  function elkPositions(nodes, result, origin) {
    const placed = result.children ?? [];
    if (!placed.length) return new Map();
    const minX = Math.min(...placed.map((c) => c.x ?? 0));
    const minY = Math.min(...placed.map((c) => c.y ?? 0));
    const byKey = new Map(placed.map((c) => [c.id, c]));
    const out = new Map();
    nodes.forEach((n, i) => {
      const c = byKey.get(`n${i}`);
      if (c) out.set(n.id, { x: origin.x + (c.x ?? 0) - minX, y: origin.y + (c.y ?? 0) - minY });
    });
    return out;
  }

  /** Lays the graph out with an ELK instance: a Map of node id → { x, y }. */
  async function tidyLayout(elk, nodes, edges, links, origin) {
    if (!nodes.length) return new Map();
    const result = await elk.layout(elkGraph(nodes, edges, links));
    return elkPositions(nodes, result, origin);
  }

  window.DenonLayout = Object.freeze({ elkGraph, elkPositions, tidyLayout });
})();
