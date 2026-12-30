import { describe, expect, it, vi } from "vitest";
import { getSessionMe } from "@/lib/session";
import { getRenderAccessToken } from "@/lib/sessionToken";

const { get, post, write, clear, read } = vi.hoisted(() => ({
  get: vi.fn(), post: vi.fn(), write: vi.fn(), clear: vi.fn(), read: vi.fn()
}));
vi.mock("server-only", () => ({}));
vi.mock("next/headers", () => ({ headers: async () => new Headers() }));
vi.mock("@/lib/trnClient", () => ({ getTrnClient: () => ({ GET: get, POST: post }) }));
vi.mock("@/lib/authCookies", () => ({
  getAuthCookies: read, shouldRefreshAccessToken: () => true,
  setAuthCookies: write, clearAuthCookies: clear
}));

describe("session cookie ownership", () => {
  it.each([null, "stale"])("render leaves refresh cookies alone after proxy failure (%s)", async (accessToken) => {
    read.mockResolvedValue({ accessToken, refreshToken: "original" });
    get.mockResolvedValue({ response: { status: 401 } });
    await getRenderAccessToken();
    expect(await getSessionMe()).toEqual({ authenticated: false });
    expect(post).not.toHaveBeenCalled();
    expect(write).not.toHaveBeenCalled();
    expect(clear).not.toHaveBeenCalled();
  });

  it("persists rotation inside the writable session route", async () => {
    read.mockResolvedValue({ refreshToken: "original" });
    post.mockResolvedValue({ data: { accessToken: "new", refreshToken: "rotated" } });
    get.mockResolvedValue({ data: { subject: "user" }, response: { status: 200 } });
    expect((await getSessionMe("route")).authenticated).toBe(true);
    expect(write).toHaveBeenCalledWith({ accessToken: "new", refreshToken: "rotated" });
  });
});
