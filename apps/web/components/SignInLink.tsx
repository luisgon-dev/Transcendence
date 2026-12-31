"use client";

import Link from "next/link";
import { usePathname, useSearchParams } from "next/navigation";
import { Suspense } from "react";

import { accountEntry } from "@/lib/authReturn";

function CurrentPageLink({ className }: { className: string }) {
  const pathname = usePathname();
  const filters = useSearchParams();
  const href = accountEntry("login", `${pathname}?${filters}`);
  return <Link prefetch={false} href={href} className={className}>Sign in</Link>;
}

export function SignInLink({ className }: { className: string }) {
  return (
    <Suspense fallback={<Link prefetch={false} href="/account/login" className={className}>Sign in</Link>}>
      <CurrentPageLink className={className} />
    </Suspense>
  );
}
