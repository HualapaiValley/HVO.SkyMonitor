const route = "/api/v1/operations/settings";
const scene = "sceneContent";

function groupRoute(group) {
    return route + "/" + encodeURIComponent(group);
}

async function json(response) {
    if (!response.ok) {
        throw new Error(`Settings request failed (${response.status}).`);
    }
    return response.json();
}

export async function load() {
    return loadGroup(scene);
}

export async function loadGroup(group) {
    return json(await fetch(groupRoute(group), { cache: "no-store" }));
}

export async function preview(values) {
    return json(await fetch(`${groupRoute(scene)}/preview`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(values)
    }));
}

export async function save(request) {
    return saveGroup(scene, request);
}

export async function saveGroup(group, request) {
    const token = await json(await fetch("/api/internal/deployment/antiforgery", { cache: "no-store" }));
    const response = await fetch(groupRoute(group), {
        method: "PUT",
        headers: { "Content-Type": "application/json", [token.headerName]: token.requestToken },
        body: JSON.stringify(request)
    });
    if (response.ok) {
        return { receipt: await response.json() };
    }
    const problem = await response.json().catch(() => ({}));
    const details = Object.values(problem.errors ?? problem.settings ?? {}).flat();
    return { message: details.length ? details.join(" ") : problem.title, reload: problem.code === "settings.conflict" };
}
