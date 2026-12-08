const route = "/api/v1/operations/settings/sceneContent";

async function json(response) {
    if (!response.ok) {
        throw new Error(`Scene settings request failed (${response.status}).`);
    }
    return response.json();
}

export async function load() {
    return json(await fetch(route, { cache: "no-store" }));
}

export async function preview(values) {
    return json(await fetch(`${route}/preview`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(values)
    }));
}

export async function save(request) {
    const token = await json(await fetch("/api/internal/deployment/antiforgery", { cache: "no-store" }));
    const response = await fetch(route, {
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
