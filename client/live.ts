import { useEffect } from "react";

const happened = "tracecase:happened";
/** Something about cases or notices changed, here or on the server. Everything that shows them loads again. */
export const announce = () => dispatchEvent(new Event(happened));

export function useChanges(reload: () => void) {
  useEffect(() => {
    addEventListener(happened, reload);
    return () => removeEventListener(happened, reload);
  }, [reload]);
}

const RETRY = 15_000;

/**
 * Listens for changes while the page is visible. Browsers allow few open connections to one site, so tabs in the
 * background let go of theirs. Without a connection the page simply asks again every few seconds.
 */
export function useFeed() {
  useEffect(() => {
    let feed: EventSource | undefined;
    const open = () => {
      feed?.close();
      feed = new EventSource("/api/events");
      feed.onmessage = announce; // The first message comes at once and covers what was missed.
    };
    const turn = () => {
      if (document.hidden) feed?.close();
      else open();
    };
    const timer = setInterval(() => {
      if (document.hidden || feed?.readyState === EventSource.OPEN) return;
      announce();
      // After a refusal, such as a restarting server, the browser does not try again by itself.
      if (feed?.readyState === EventSource.CLOSED) open();
    }, RETRY);
    turn();
    document.addEventListener("visibilitychange", turn);
    return () => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", turn);
      feed?.close();
    };
  }, []);
}
