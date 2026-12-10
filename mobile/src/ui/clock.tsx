import { useEffect, useState, type ReactNode } from "react";

/** The time now, ticking every `every` ms. Use it in the small piece that shows a time, so only that re-renders. */
export function useNow(every: number): number {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), every);
    return () => clearInterval(timer);
  }, [every]);
  return now;
}

/** Renders `children(now)`, ticking every `every` ms, without re-rendering what's around it. */
export function Ticking({ every, children }: { every: number; children: (now: number) => ReactNode }) {
  return <>{children(useNow(every))}</>;
}
