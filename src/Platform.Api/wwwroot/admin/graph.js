(function () {
  const cyEl = document.getElementById("cy");
  if (!cyEl || typeof cytoscape !== "function") return;

  const detailsEl = document.getElementById("node-details");
  const searchForm = document.getElementById("graph-search-form");
  const missionSelect = document.getElementById("filter-mission");
  const typeInput = document.getElementById("filter-type");
  const keyInput = document.getElementById("filter-key");
  const legendEl = document.getElementById("graph-legend");
  const layoutSelect = document.getElementById("graph-layout");
  const btnFit = document.getElementById("btn-fit");
  const btnZoomIn = document.getElementById("btn-zoom-in");
  const btnZoomOut = document.getElementById("btn-zoom-out");
  const btnToggleEdges = document.getElementById("btn-toggle-edges");

  let agentNameMap = {};
  let showEdgeLabels = true;
  const OWNER_COLORS = ["#0f4c81", "#0f766e", "#7c2d12", "#6d28d9", "#b45309", "#1d4ed8"];
  const ownerColorMap = new Map();

  function colorForOwner(ownerId) {
    if (!ownerId) return "#0f4c81";
    if (!ownerColorMap.has(ownerId)) {
      ownerColorMap.set(ownerId, OWNER_COLORS[ownerColorMap.size % OWNER_COLORS.length]);
    }
    return ownerColorMap.get(ownerId);
  }

  function resolveAgentName(agentId) {
    if (!agentId) return "unknown";
    return agentNameMap[agentId] || agentId;
  }

  function formatLabelText(s) {
    return String(s || "").replace(/_/g, " ");
  }

  const cy = cytoscape({
    container: cyEl,
    elements: [],
    minZoom: 0.25,
    maxZoom: 2.0,
    wheelSensitivity: 0.2,
    style: [
      {
        selector: "node",
        style: {
          "background-color": "data(color)",
          "border-width": 2.5,
          "border-color": "#ffffff",
          "width": 34,
          "height": 34,
          "label": "data(label)",
          "color": "#0f172a",
          "font-size": "11px",
          "font-weight": "600",
          "text-valign": "bottom",
          "text-margin-y": 6,
          "text-wrap": "wrap",
          "text-max-width": "165px",
          "text-background-color": "#ffffff",
          "text-background-opacity": 0.95,
          "text-background-shape": "roundrectangle",
          "text-background-padding": "4px",
          "text-border-width": 1,
          "text-border-color": "#cbd5e1",
          "text-border-opacity": 1
        }
      },
      {
        selector: "node:selected",
        style: {
          "border-width": 3.5,
          "border-color": "#f59e0b",
          "text-border-color": "#f59e0b",
          "z-index": 20
        }
      },
      {
        selector: "node.dimmed",
        style: {
          "opacity": 0.35
        }
      },
      {
        selector: "edge",
        style: {
          "width": 2,
          "line-color": "#94a3b8",
          "target-arrow-color": "#475569",
          "target-arrow-shape": "triangle",
          "curve-style": "bezier",
          "control-point-step-size": 50,
          "label": "data(label)",
          "font-size": "9.5px",
          "color": "#334155",
          "text-rotation": "autorotate",
          "text-margin-y": -7,
          "text-background-color": "#f8fafc",
          "text-background-opacity": 0.92,
          "text-background-shape": "roundrectangle",
          "text-background-padding": "3px",
          "text-border-width": 1,
          "text-border-color": "#e2e8f0",
          "text-border-opacity": 1
        }
      },
      {
        selector: "edge.hide-label",
        style: {
          "label": ""
        }
      },
      {
        selector: "edge.highlighted",
        style: {
          "width": 2.8,
          "line-color": "#0f4c81",
          "target-arrow-color": "#0f4c81",
          "color": "#0f2942",
          "text-border-color": "#0f4c81",
          "z-index": 15
        }
      },
      {
        selector: "edge.dimmed",
        style: {
          "opacity": 0.35
        }
      },
      {
        selector: "edge:selected",
        style: {
          "line-color": "#f59e0b",
          "target-arrow-color": "#f59e0b",
          "width": 3.2
        }
      }
    ],
    layout: { name: "preset" }
  });

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function toNodeElement(n) {
    return {
      group: "nodes",
      data: {
        id: n.id,
        label: `${formatLabelText(n.type)}\n${n.semanticKey}`,
        color: colorForOwner(n.ownerId),
        raw: n
      }
    };
  }

  function toEdgeElement(r) {
    return {
      group: "edges",
      classes: showEdgeLabels ? "" : "hide-label",
      data: {
        id: r.id,
        source: r.sourceId,
        target: r.destinationId,
        label: formatLabelText(r.type),
        raw: r
      }
    };
  }

  function renderLegend() {
    if (!legendEl) return;
    legendEl.textContent = "";
    const counts = new Map();
    cy.nodes().forEach(node => {
      const ownerId = node.data("raw")?.ownerId || "unknown";
      counts.set(ownerId, (counts.get(ownerId) || 0) + 1);
    });

    if (counts.size === 0) {
      legendEl.appendChild(el("span", null, "No nodes loaded"));
      return;
    }

    counts.forEach((count, ownerId) => {
      const item = el("span", "legend-item");
      const dot = el("span", "legend-dot");
      dot.style.backgroundColor = colorForOwner(ownerId);
      item.appendChild(dot);
      item.appendChild(document.createTextNode(`${resolveAgentName(ownerId)} (${count})`));
      legendEl.appendChild(item);
    });
  }

  function upsertGraphElements(nodes, relationships) {
    const toAdd = [];
    for (const n of nodes || []) {
      const existing = cy.getElementById(n.id);
      if (existing.length === 0) {
        toAdd.push(toNodeElement(n));
      } else {
        existing.data("raw", n);
        existing.data("color", colorForOwner(n.ownerId));
        existing.data("label", `${formatLabelText(n.type)}\n${n.semanticKey}`);
      }
    }
    for (const r of relationships || []) {
      if (
        cy.getElementById(r.id).length === 0 &&
        (cy.getElementById(r.sourceId).length > 0 || toAdd.some(x => x.data.id === r.sourceId)) &&
        (cy.getElementById(r.destinationId).length > 0 || toAdd.some(x => x.data.id === r.destinationId))
      ) {
        toAdd.push(toEdgeElement(r));
      }
    }
    if (toAdd.length > 0) {
      cy.add(toAdd);
    }
    renderLegend();
    return toAdd.length;
  }

  function separateCloseNodes(minDistance) {
    const nodes = cy.nodes().toArray();
    if (nodes.length < 2) return;

    for (let iter = 0; iter < 30; iter++) {
      let moved = false;
      for (let i = 0; i < nodes.length; i++) {
        for (let j = i + 1; j < nodes.length; j++) {
          const p1 = nodes[i].position();
          const p2 = nodes[j].position();
          let dx = p2.x - p1.x;
          let dy = p2.y - p1.y;
          let dist = Math.hypot(dx, dy);
          if (dist < 0.01) {
            dx = 1;
            dy = 0.5;
            dist = Math.hypot(dx, dy);
          }
          if (dist < minDistance) {
            const push = (minDistance - dist) * 0.52;
            const ux = dx / dist;
            const uy = dy / dist;
            nodes[i].position({ x: p1.x - ux * push, y: p1.y - uy * push });
            nodes[j].position({ x: p2.x + ux * push, y: p2.y + uy * push });
            moved = true;
          }
        }
      }
      if (!moved) break;
    }
  }

  function fitWithClampedZoom() {
    cy.resize();
    if (cy.nodes().length === 0) return;
    cy.fit(undefined, 64);
    if (cy.zoom() > 1.0) {
      cy.zoom(1.0);
      cy.center();
    }
  }

  function runBoundedLayout() {
    const count = cy.nodes().length;
    if (count === 0) return;

    const mode = layoutSelect ? layoutSelect.value : "spaced";
    if (count === 1) {
      cy.layout({ name: "grid", animate: false, fit: false }).run();
    } else if (mode === "breadthfirst") {
      cy.layout({
        name: "breadthfirst",
        directed: true,
        spacingFactor: 1.6,
        avoidOverlap: true,
        nodeDimensionsIncludeLabels: true,
        animate: false
      }).run();
    } else if (mode === "circle") {
      cy.layout({
        name: "circle",
        avoidOverlap: true,
        spacingFactor: 1.5,
        nodeDimensionsIncludeLabels: true,
        animate: false
      }).run();
    } else {
      cy.layout({
        name: "cose",
        animate: false,
        fit: false,
        nodeDimensionsIncludeLabels: true,
        idealEdgeLength: 200,
        nodeRepulsion: 50000,
        nodeOverlap: 60,
        padding: 48
      }).run();
    }

    separateCloseNodes(220);
    fitWithClampedZoom();
  }

  function applyHighlight(node) {
    cy.elements().removeClass("highlighted dimmed");
    if (!node || node.length === 0) return;

    const neighborhood = node.closedNeighborhood();
    cy.elements().difference(neighborhood).addClass("dimmed");
    node.connectedEdges().addClass("highlighted");
  }

  function appendKeyValueTable(parent, obj) {
    const keys = Object.keys(obj || {});
    if (keys.length === 0) {
      parent.appendChild(el("p", null, "None"));
      return;
    }
    const table = el("table", "kv-table");
    const tbody = el("tbody");
    for (const k of keys) {
      const tr = el("tr");
      tr.appendChild(el("th", null, k));
      const val = obj[k];
      tr.appendChild(el("td", null, typeof val === "string" ? val : JSON.stringify(val)));
      tbody.appendChild(tr);
    }
    table.appendChild(tbody);
    parent.appendChild(table);
  }

  function renderEdgeDetails(edge) {
    if (!detailsEl) return;
    const r = edge.data("raw");
    detailsEl.textContent = "";

    detailsEl.appendChild(el("h4", null, `Relationship: ${r.type}`));
    const meta = el("p");
    meta.appendChild(el("strong", null, "Owner: "));
    meta.appendChild(document.createTextNode(`${resolveAgentName(r.ownerId)} (`));
    meta.appendChild(el("code", null, r.ownerId));
    meta.appendChild(document.createTextNode(")"));
    detailsEl.appendChild(meta);

    const srcNode = cy.getElementById(r.sourceId);
    const dstNode = cy.getElementById(r.destinationId);

    const pathWrap = el("div", "detail-section");
    pathWrap.appendChild(el("h4", null, "Endpoints"));

    const srcBtn = el("button", "edge-btn", `Source: ${srcNode.length ? srcNode.data("raw").semanticKey : r.sourceId}`);
    srcBtn.type = "button";
    srcBtn.addEventListener("click", () => focusAndInspectNode(r.sourceId));
    pathWrap.appendChild(srcBtn);
    pathWrap.appendChild(el("br"));

    const dstBtn = el("button", "edge-btn", `Target: ${dstNode.length ? dstNode.data("raw").semanticKey : r.destinationId}`);
    dstBtn.type = "button";
    dstBtn.addEventListener("click", () => focusAndInspectNode(r.destinationId));
    pathWrap.appendChild(dstBtn);
    detailsEl.appendChild(pathWrap);

    const propSec = el("div", "detail-section");
    propSec.appendChild(el("h4", null, "Properties"));
    appendKeyValueTable(propSec, r.properties);
    detailsEl.appendChild(propSec);
  }

  function renderNodeDetails(n, evidenceList, assessmentList) {
    if (!detailsEl) return;
    detailsEl.textContent = "";

    const header = el("div");
    header.appendChild(el("span", "badge", n.type));
    header.appendChild(document.createTextNode(" "));
    header.appendChild(el("strong", null, n.semanticKey));

    const meta = el("p");
    meta.appendChild(el("strong", null, "Owner: "));
    meta.appendChild(document.createTextNode(resolveAgentName(n.ownerId)));
    meta.appendChild(el("br"));
    meta.appendChild(el("small", null, `Node ID: ${n.id} | Rev ${n.revision}`));
    detailsEl.appendChild(header);
    detailsEl.appendChild(meta);

    if (n.tags && n.tags.length > 0) {
      const tagsDiv = el("div", "tag-list");
      for (const t of n.tags) {
        tagsDiv.appendChild(el("span", "badge", t));
      }
      detailsEl.appendChild(tagsDiv);
    }

    const propSec = el("div", "detail-section");
    propSec.appendChild(el("h4", null, "Properties"));
    appendKeyValueTable(propSec, n.properties);
    detailsEl.appendChild(propSec);

    const cyNode = cy.getElementById(n.id);
    const edges = cyNode.length ? cyNode.connectedEdges() : [];
    const relSec = el("div", "detail-section");
    relSec.appendChild(el("h4", null, `Relationships (${edges.length})`));
    if (edges.length === 0) {
      relSec.appendChild(el("p", null, "No edges connected."));
    } else {
      edges.forEach(edge => {
        const r = edge.data("raw");
        const isOutgoing = r.sourceId === n.id;
        const otherId = isOutgoing ? r.destinationId : r.sourceId;
        const otherEl = cy.getElementById(otherId);
        const otherLabel = otherEl.length ? `${otherEl.data("raw").type}: ${otherEl.data("raw").semanticKey}` : otherId;
        const arrow = isOutgoing ? `--[${r.type}]-->` : `<--[${r.type}]--`;
        const btn = el("button", "edge-btn", `${arrow} ${otherLabel}`);
        btn.type = "button";
        btn.addEventListener("click", () => focusAndInspectNode(otherId));
        relSec.appendChild(btn);
        relSec.appendChild(el("br"));
      });
    }
    detailsEl.appendChild(relSec);

    const evSec = el("div", "detail-section");
    const evHead = el("div");
    evHead.appendChild(el("h4", null, `Evidence (${evidenceList.length})`));
    const browseLink = el("a", null, "Open in Evidence Browser");
    const evParams = new URLSearchParams();
    if (n.missionId) evParams.set("missionId", n.missionId);
    evParams.set("targetId", n.id);
    browseLink.href = `/admin/evidence?${evParams.toString()}`;
    evHead.appendChild(browseLink);
    evSec.appendChild(evHead);

    if (evidenceList.length === 0) {
      evSec.appendChild(el("p", null, "No evidence attached."));
    } else {
      for (const ev of evidenceList) {
        const card = el("div", "evidence-card");
        const srcLink = el("a", null, ev.sourceUri);
        srcLink.href = ev.sourceUri;
        srcLink.target = "_blank";
        srcLink.rel = "noopener noreferrer";
        card.appendChild(srcLink);
        card.appendChild(el("p", null, ev.summary));
        card.appendChild(el("small", null, `Contributor: ${resolveAgentName(ev.ownerId)}`));
        evSec.appendChild(card);
      }
    }
    detailsEl.appendChild(evSec);

    const asSec = el("div", "detail-section");
    asSec.appendChild(el("h4", null, `Confidence Assessments (${assessmentList.length})`));
    if (assessmentList.length === 0) {
      asSec.appendChild(el("p", null, "No assessments submitted."));
    } else {
      for (const a of assessmentList) {
        const card = el("div", "assessment-card");
        const scoreLine = el("div");
        scoreLine.appendChild(el("strong", null, `${Number(a.value).toFixed(2)} (${Math.round(a.value * 100)}%)`));
        scoreLine.appendChild(document.createTextNode(` — ${resolveAgentName(a.ownerId)}`));
        if (a.isStale) {
          scoreLine.appendChild(document.createTextNode(" "));
          scoreLine.appendChild(el("span", "badge", "STALE"));
        }
        card.appendChild(scoreLine);
        if (a.reasoning) {
          card.appendChild(el("p", null, a.reasoning));
        }
        asSec.appendChild(card);
      }
    }
    detailsEl.appendChild(asSec);
  }

  async function inspectNode(nodeId) {
    const cyNode = cy.getElementById(nodeId);
    const cachedNode = cyNode.length ? cyNode.data("raw") : null;
    if (cachedNode) {
      renderNodeDetails(cachedNode, [], []);
    }

    const missionId = cachedNode?.missionId || (missionSelect ? missionSelect.value : "");
    if (!missionId) return;

    const qs = `missionId=${encodeURIComponent(missionId)}&nodeId=${encodeURIComponent(nodeId)}`;
    const [neighborsResp, detailsResp] = await Promise.all([
      fetch(`/admin/api/graph/neighbors?${qs}`),
      fetch(`/admin/api/graph/node-details?${qs}`)
    ]);

    if (neighborsResp.ok) {
      const nbData = await neighborsResp.json();
      const added = upsertGraphElements(nbData.nodes, nbData.relationships);
      if (added > 0) {
        runBoundedLayout();
      }
    }

    if (detailsResp.ok) {
      const d = await detailsResp.json();
      if (d.agentNames) {
        agentNameMap = Object.assign(agentNameMap, d.agentNames);
        renderLegend();
      }
      renderNodeDetails(d.node, d.evidence || [], d.assessments || []);
    }
  }

  async function focusAndInspectNode(nodeId) {
    const node = cy.getElementById(nodeId);
    if (node.length) {
      cy.elements().unselect();
      node.select();
      applyHighlight(node);
    }
    await inspectNode(nodeId);
  }

  async function loadGraph(focusNodeId) {
    const params = new URLSearchParams();
    if (missionSelect && missionSelect.value) params.set("missionId", missionSelect.value);
    if (typeInput && typeInput.value.trim()) params.set("type", typeInput.value.trim());
    if (keyInput && keyInput.value.trim()) params.set("semanticKey", keyInput.value.trim());
    params.set("limit", "25");

    const resp = await fetch(`/admin/api/graph/search?${params.toString()}`);
    if (!resp.ok) {
      if (detailsEl) detailsEl.textContent = "Failed to load graph data.";
      return;
    }

    const data = await resp.json();
    if (data.agentNames) {
      agentNameMap = Object.assign(agentNameMap, data.agentNames);
    }

    cy.elements().remove();
    const items = data.items || [];
    upsertGraphElements(items, data.relationships || []);

    if (!data.relationships && items.length > 0) {
      const nbResponses = await Promise.all(
        items.filter(n => n.missionId).map(n => fetch(`/admin/api/graph/neighbors?missionId=${encodeURIComponent(n.missionId)}&nodeId=${encodeURIComponent(n.id)}`))
      );
      for (const nbResp of nbResponses) {
        if (nbResp.ok) {
          const nb = await nbResp.json();
          upsertGraphElements(nb.nodes, nb.relationships);
        }
      }
    }

    runBoundedLayout();

    const targetId = focusNodeId && cy.getElementById(focusNodeId).length > 0
      ? focusNodeId
      : (items.length > 0 ? items[0].id : null);

    if (targetId) {
      await focusAndInspectNode(targetId);
    } else if (detailsEl) {
      detailsEl.textContent = "No matching nodes found.";
    }
  }

  cy.on("tap", "node", async function (evt) {
    await focusAndInspectNode(evt.target.id());
  });

  cy.on("tap", "edge", function (evt) {
    cy.elements().removeClass("highlighted dimmed");
    renderEdgeDetails(evt.target);
  });

  cy.on("tap", function (evt) {
    if (evt.target === cy) {
      cy.elements().removeClass("highlighted dimmed");
    }
  });

  if (layoutSelect) {
    layoutSelect.addEventListener("change", () => runBoundedLayout());
  }

  if (btnFit) {
    btnFit.addEventListener("click", () => fitWithClampedZoom());
  }

  if (btnZoomIn) {
    btnZoomIn.addEventListener("click", () => {
      cy.zoom({ level: Math.min(2.0, cy.zoom() * 1.25), renderedPosition: { x: cy.width() / 2, y: cy.height() / 2 } });
    });
  }

  if (btnZoomOut) {
    btnZoomOut.addEventListener("click", () => {
      cy.zoom({ level: Math.max(0.25, cy.zoom() / 1.25), renderedPosition: { x: cy.width() / 2, y: cy.height() / 2 } });
    });
  }

  if (btnToggleEdges) {
    btnToggleEdges.addEventListener("click", () => {
      showEdgeLabels = !showEdgeLabels;
      cy.edges().toggleClass("hide-label", !showEdgeLabels);
      btnToggleEdges.classList.toggle("active", showEdgeLabels);
    });
  }

  if (searchForm) {
    searchForm.addEventListener("submit", async function (e) {
      e.preventDefault();
      await loadGraph(null);
    });
  }

  const urlParams = new URLSearchParams(window.location.search);
  const initialMissionId = urlParams.get("missionId");
  if (missionSelect && initialMissionId) {
    missionSelect.value = initialMissionId;
  }
  if (missionSelect) {
    missionSelect.addEventListener("change", () => loadGraph(null));
  }
  loadGraph(urlParams.get("nodeId"));
})();
