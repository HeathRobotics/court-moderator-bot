import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError, apiGet, apiPost } from "./api";

function mockFetch(status: number, body: unknown) {
  const fn = vi.fn().mockResolvedValue(
    new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }),
  );
  vi.stubGlobal("fetch", fn);
  return fn;
}

afterEach(() => vi.unstubAllGlobals());

describe("api", () => {
  it("postSendsAppHeader", async () => {
    const fetchMock = mockFetch(200, { ok: true });
    await apiPost("/api/things", { a: 1 });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("/api/things");
    expect(init.method).toBe("POST");
    expect(init.credentials).toBe("same-origin");
    expect(init.headers["X-Court-Moderator"]).toBe("1");
    expect(init.headers["Content-Type"]).toBe("application/json");
    expect(init.body).toBe(JSON.stringify({ a: 1 }));
  });

  it("errorsCarryServerMessage", async () => {
    mockFetch(400, { error: "Bad code" });
    await expect(apiPost("/api/x", {})).rejects.toMatchObject({ status: 400, message: "Bad code" });
    mockFetch(500, {});
    const err = await apiGet("/api/x").catch((e: unknown) => e) as ApiError;
    expect(err).toBeInstanceOf(ApiError);
    expect(err.status).toBe(500);
  });

  it("getRedirectsToSignInOn401", async () => {
    mockFetch(401, { error: "no" });
    const assign = vi.fn();
    vi.stubGlobal("location", { assign, pathname: "/app/cases/1" });
    await expect(apiGet("/api/me")).rejects.toMatchObject({ status: 401 });
    expect(assign).toHaveBeenCalledWith("/app/signin");
  });

  it("getDoesNotRedirectOn401WhenAlreadyOnSignIn", async () => {
    mockFetch(401, { error: "no" });
    const assign = vi.fn();
    vi.stubGlobal("location", { assign, pathname: "/app/signin" });
    await expect(apiGet("/api/me")).rejects.toMatchObject({ status: 401 });
    expect(assign).not.toHaveBeenCalled();
  });
});
