const canvasState = new WeakMap();

export function zoom(viewport, direction) {
    const scale = viewport?.querySelector(".canvas-scale");
    const diagram = scale?.firstElementChild;
    if (!diagram) return;

    let state = canvasState.get(viewport);
    if (!state) {
        state = { scale: 1, pointer: null };
        canvasState.set(viewport, state);
        viewport.addEventListener("pointerdown", event => {
            if (event.button !== 0 || event.target.closest("button,a,input,[draggable=true]")) return;
            state.pointer = { x: event.clientX, y: event.clientY, left: viewport.scrollLeft, top: viewport.scrollTop };
            viewport.setPointerCapture(event.pointerId);
            viewport.classList.add("panning");
        });
        viewport.addEventListener("pointermove", event => {
            if (!state.pointer) return;
            viewport.scrollLeft = state.pointer.left + state.pointer.x - event.clientX;
            viewport.scrollTop = state.pointer.top + state.pointer.y - event.clientY;
        });
        viewport.addEventListener("lostpointercapture", () => {
            state.pointer = null;
            viewport.classList.remove("panning");
        });
    }

    const width = diagram.offsetWidth;
    const height = diagram.offsetHeight;
    if (!width || !height) return;
    const fit = Math.min(1, (viewport.clientWidth - 26) / width, (viewport.clientHeight - 40) / height);
    const minScale = (viewport.closest(".pipeline-builder")?.clientWidth ?? viewport.clientWidth) <= 720 ? 1 : 0.35;
    const factor = Math.max(minScale, Math.min(1.5, direction === 0 ? fit : state.scale * (direction > 0 ? 1.2 : 1 / 1.2)));
    const centerX = (viewport.scrollLeft + viewport.clientWidth / 2) / state.scale;
    const centerY = (viewport.scrollTop + viewport.clientHeight / 2) / state.scale;
    diagram.style.transform = `scale(${factor})`;
    scale.style.width = `${width * factor}px`;
    scale.style.height = `${height * factor}px`;
    viewport.scrollLeft = direction === 0 ? 0 : centerX * factor - viewport.clientWidth / 2;
    viewport.scrollTop = direction === 0 ? 0 : centerY * factor - viewport.clientHeight / 2;
    state.scale = factor;
}

export function focusInspector(inspector) {
    if (!inspector) return;
    inspector.focus({ preventScroll: true });
    const section = Array.from(inspector.querySelectorAll("details[open]")).find(item => item.id);
    if (section) inspector.scrollTop = Math.max(0, section.offsetTop - inspector.offsetTop - 12);
}

export function download(json) {
    const url = URL.createObjectURL(new Blob([json], { type: "application/json" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = "pipeline-graph.json";
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export function drawOverlay(canvas, preview) {
    const ctx = canvas?.getContext("2d");
    if (!ctx) return;
    const { width, height } = canvas;
    const cx = width / 2;
    const cy = height / 2;
    const radius = height * 0.46;
    ctx.clearRect(0, 0, width, height);
    ctx.fillStyle = "#070b12";
    ctx.fillRect(0, 0, width, height);
    ctx.save();
    ctx.beginPath();
    ctx.arc(cx, cy, radius, 0, 2 * Math.PI);
    ctx.clip();
    const sky = ctx.createRadialGradient(cx - 20, cy + 24, 10, cx, cy, radius);
    sky.addColorStop(0, "#1c3450");
    sky.addColorStop(1, "#080d17");
    ctx.fillStyle = sky;
    ctx.fillRect(0, 0, width, height);

    let seed = 48191;
    const random = () => {
        seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
        return seed / 4294967296;
    };
    for (let i = 0; i < 260; i++) {
        const x = cx + (random() * 2 - 1) * radius;
        const y = cy + (random() * 2 - 1) * radius;
        const size = random() < 0.1 ? 2 : 1;
        ctx.globalAlpha = 0.2 + random() * 0.7;
        ctx.fillStyle = i % 5 === 0 ? "#afd7ff" : "#e6eaf5";
        ctx.fillRect(x, y, size, size);
    }
    ctx.globalAlpha = 1;
    ctx.restore();

    const values = preview.controls;
    const enabled = key => values[key] !== "False";
    const number = (key, fallback, maximum) => Math.max(1, Math.min(maximum, Number(values[key]) || fallback));
    const font = (key, px) => values[key] === "PlexRegular" ? `${px}px system-ui, sans-serif` :
        `${values[key] === "MonoBold" ? "bold " : ""}${px}px Menlo, Consolas, monospace`;
    const line = (points, color, thickness = 1) => {
        ctx.beginPath();
        ctx.moveTo(...points[0]);
        for (const point of points.slice(1)) ctx.lineTo(...point);
        ctx.strokeStyle = color;
        ctx.lineWidth = thickness;
        ctx.stroke();
    };
    const text = (value, x, y, color = "#e6edf3") => {
        ctx.fillStyle = color;
        ctx.fillText(value, x, y);
    };

    if (!preview.enabled) {
        ctx.font = "12px system-ui";
        text("Layer disabled", 14, height - 14);
        return;
    }
    switch (preview.kind) {
        case "SceneStylePresentationLayerV1": {
            const stars = [[214, 73, "Vega"], [265, 98, "Deneb"], [247, 136, "Sadr"], [309, 163, "Albireo"], [315, 79, "Fawaris"], [349, 109, "Gienah"], [315, 210, "Altair"]];
            if (enabled("drawConstellationLines")) {
                const color = values.constellationLineColor || "#60a0ff";
                const thickness = number("constellationLineThickness", 2, 8);
                line([stars[1].slice(0, 2), stars[2].slice(0, 2), stars[3].slice(0, 2)], color, thickness);
                line([stars[4].slice(0, 2), stars[2].slice(0, 2), stars[5].slice(0, 2)], color, thickness);
            }
            if (enabled("drawImageCircle")) {
                ctx.beginPath();
                ctx.arc(cx, cy, radius, 0, Math.PI * 2);
                ctx.strokeStyle = "#b5c8dc";
                ctx.lineWidth = 1;
                ctx.stroke();
            }
            if (enabled("drawCardinalDirections")) {
                ctx.font = font("cardinalFont", 10 + number("cardinalScale", 2, 8));
                const color = values.cardinalColor || "#fff";
                text("N", cx - 4, 28, color);
                text("S", cx - 4, height - 16, color);
                text("E", cx - radius + 7, cy, color);
                text("W", cx + radius - 15, cy, color);
            }
            ctx.font = font("labelFont", 8 + number("labelScale", 2, 8));
            for (const [x, y, name] of stars) {
                if (enabled("drawMarkers")) {
                    const size = number("markerRadius", 3, 12) / 2;
                    if (values.pointGlyph === "Crosshair") {
                        line([[x - size, y], [x + size, y]], "#bde8ff");
                        line([[x, y - size], [x, y + size]], "#bde8ff");
                    } else {
                        ctx.beginPath();
                        ctx.arc(x, y, size, 0, 2 * Math.PI);
                        ctx.fillStyle = "#bde8ff";
                        ctx.fill();
                    }
                }
                if (enabled("drawLabels") || values.expectedPositionDiagnostics === "True")
                    text(name + (values.expectedPositionDiagnostics === "True" ? " (expected)" : ""), x + 5, y - 3, values.labelColor || "#ead19f");
            }
            if (values.includeDeepSkyLayer === "True") {
                ctx.strokeStyle = "#8bd2ac";
                ctx.strokeRect(221, 173, 8, 8);
                text("M 57", 232, 180, "#8bd2ac");
            }
            break;
        }
        case "FrameFactsPresentationLayerV1":
            for (const corner of preview.corners) {
                if (corner.lines.length === 0) continue;
                const size = corner.size;
                const lineHeight = size + 4;
                const right = corner.anchor.endsWith("Right");
                const bottom = corner.anchor.startsWith("Bottom");
                ctx.font = `${corner.font === "MonoBold" ? "bold " : ""}${size}px ${corner.font === "PlexRegular" ? "system-ui, sans-serif" : "Menlo, Consolas, monospace"}`;
                const panelWidth = Math.max(...corner.lines.map(value => ctx.measureText(value).width)) + 14;
                const panelHeight = corner.lines.length * lineHeight + 10;
                const x = right ? width - panelWidth - 7 : 7;
                const y = bottom ? height - panelHeight - 7 : 7;
                ctx.fillStyle = "rgba(3,8,14,.82)";
                ctx.fillRect(x, y, panelWidth, panelHeight);
                corner.lines.forEach((value, i) => text(value, x + 7, y + size + 5 + i * lineHeight, corner.color));
            }
            break;
        case "CloudPresentationLayer":
        case "WeatherCloudOverlay": {
            const poly = [[184, 133], [222, 116], [260, 140], [259, 179], [221, 192], [182, 164], [184, 133]];
            line(poly, "#f793c9", number("lineThickness", 1, 8));
            ctx.fillStyle = "rgba(245,110,182,.24)";
            ctx.fill();
            ctx.font = "12px Menlo, Consolas, monospace";
            if (enabled("drawLabels")) {
                text("Cloud cover 17%", 190, 157, "#ffd1ea");
                if (preview.kind === "WeatherCloudOverlay") text("12.6 °C  ·  RH 28%", 18, height - 18);
            }
            break;
        }
        case "CaptureSatelliteLayer":
            line([[170, 181], [220, 158], [280, 117], [337, 93], [371, 88]], "#64d8ff", 2);
            line([[211, 221], [260, 189], [320, 161], [367, 147]], "#aa9dff", 2);
            ctx.font = "12px Menlo, Consolas, monospace";
            if (enabled("drawObjectLabels")) text("ISS (predicted)", 316, 85, "#8de5ff");
            break;
        case "PredictedSmallBodyLayer":
            ctx.strokeStyle = "#b2f5c0";
            ctx.beginPath();
            ctx.arc(253, 92, 6, 0, 2 * Math.PI);
            ctx.stroke();
            ctx.beginPath();
            ctx.arc(336, 174, 5, 0, 2 * Math.PI);
            ctx.stroke();
            ctx.font = "12px Menlo, Consolas, monospace";
            text("C/2023 A3", 263, 89, "#b2f5c0");
            text("(4) Vesta", 345, 171, "#b2f5c0");
            break;
    }
    canvas.dataset.preview = preview.kind;
}
