import { describe, expect, it } from "vitest";
import { accountEntry, accountHome, safeReturnPath } from "./authReturn";
import { safeRsoReturnPath } from "./riotRso";

describe("sign-in return destinations", () => {
  it.each([
    "/lol/summoners/euw/Two%20Words-EUW?role=BOTTOM&sort=dmg_desc&expandMatchId=EUW1_42#history",
    "/lol/summoners/kr/%ED%99%8D-KR1/coaching?window=20&championId=222&rankTier=MASTER",
    "/lol/draft?role=MIDDLE",
    "/lol/tierlist?role=BOTTOM&compare=222%2C51"
  ])("preserves the public destination across registration, login and Riot sign-in for %s", path => {
    for (const page of ["login", "register"] as const) {
      const url = new URL(accountEntry(page, path), "https://example.org");
      expect(url.searchParams.get("returnTo")).toBe(path);
    }
    expect(safeRsoReturnPath(path, "login")).toBe(path);
    expect(safeRsoReturnPath(path, "link")).toBe(accountHome);
  });

  it("keeps known filters and removes unrelated callback parameters", () => {
    expect(safeReturnPath("/lol/draft?role=TOP&token=private&code=test&returnTo=x&riotError=cancelled"))
      .toBe("/lol/draft?role=TOP");
    expect(accountEntry("login", accountHome)).toBe("/account/login");
  });

  it.each([
    null, undefined, "", new URLSearchParams(), "/admin", "/api/session/riot/start", "/account/reset-password",
    "/account/login", "//elsewhere.example", "https://example.org/lol/draft", "/\\elsewhere.example",
    "/lol/..//other", "/lol/%2e%2e/account/register", "/lol/%2Fanything", "/lol/\r\nthing", "/lol/" + "x".repeat(1800)
  ])("uses Favorites for an unsupported destination", value => {
    expect(safeReturnPath(value)).toBe(accountHome);
  });
});
