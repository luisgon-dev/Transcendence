import { safeReturnPath } from "@/lib/authReturn";
import { LoginForm } from "./LoginForm";

export default async function LoginPage({ searchParams }: {
  searchParams: Promise<{ returnTo?: string | string[]; riotError?: string | string[] }>;
}) {
  const { returnTo, riotError } = await searchParams;
  return <LoginForm returnTo={safeReturnPath(returnTo)} riotError={typeof riotError === "string" ? riotError : undefined} />;
}
