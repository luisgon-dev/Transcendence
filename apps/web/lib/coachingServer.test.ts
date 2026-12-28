import { describe, expect, it, vi } from "vitest";
import { resolveCoachingIdentity } from "@/lib/coachingServer";

const { lookup } = vi.hoisted(() => ({ lookup: vi.fn() }));
vi.mock("server-only", () => ({}));
vi.mock("@/lib/backendCall", () => ({ fetchBackendJson: lookup }));
vi.mock("@/lib/env", () => ({ getBackendBaseUrl: () => "https://backend.test/" }));

describe("coaching identity", () => {
  it("resolves the stored ID without requesting a full player profile", async () => {
    const id = "682cb434-4829-45c8-9a77-5eaa40062543";
    lookup.mockResolvedValueOnce({ ok: true, status: 200, body: id });
    const result = await resolveCoachingIdentity("na", "Some%20Player-NA1");
    expect(lookup).toHaveBeenCalledExactlyOnceWith(
      "https://backend.test/api/lol/summoners/na/Some%20Player/NA1/identity",
      { cache: "no-store" }
    );
    expect(result).toMatchObject({
      ok: true, summonerId: id, displayName: "Some Player#NA1",
      apiBase: `https://backend.test/api/lol/summoners/${id}/coaching`
    });
  });

  it.each([[404, "refresh its match history"], [503, "try again shortly"]] as const)(
    "keeps missing players distinct from service errors on %i", async (status, message) => {
      lookup.mockResolvedValueOnce({ ok: false, status, body: null });
      expect(await resolveCoachingIdentity("na", "Some%20Player-NA1"))
        .toMatchObject({ ok: false, message: expect.stringContaining(message) });
    }
  );
});
