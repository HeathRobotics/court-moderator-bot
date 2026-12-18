import { vi } from "vitest";

export type Route = [method: string, path: string | RegExp, status: number, body: unknown];

/** Stubs fetch with route-matched JSON responses; returns the mock for call inspection. */
export function mockApi(routes: Route[]) {
  const fn = vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? "GET";
    const hit = routes.find(([m, p]) => m === method && (typeof p === "string" ? url === p || url.startsWith(p + "?") : p.test(url)));
    if (!hit) return new Response(JSON.stringify({ error: `unmocked ${method} ${url}` }), { status: 500 });
    return new Response(hit[2] === 204 ? null : JSON.stringify(hit[3]), { status: hit[2], headers: { "Content-Type": "application/json" } });
  });
  vi.stubGlobal("fetch", fn);
  return fn;
}
