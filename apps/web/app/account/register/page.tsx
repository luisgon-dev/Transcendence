import { safeReturnPath } from "@/lib/authReturn";
import { RegisterForm } from "./RegisterForm";

export default async function RegisterPage({ searchParams }: {
  searchParams: Promise<{ returnTo?: string | string[] }>;
}) {
  const { returnTo } = await searchParams;
  return <RegisterForm returnTo={safeReturnPath(returnTo)} />;
}
