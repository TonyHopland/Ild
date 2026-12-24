import {
  useState,
  useCallback,
  useEffect,
  useRef,
  type Dispatch,
  type SetStateAction,
} from "react";

/**
 * Numbers what has been opened on the canvas: a loop, a version, a new canvas or
 * an empty one. Saving and AI edits keep the number. State and replies that
 * belong to one opening are told apart by it (ADR-0021).
 */
export function useOpening() {
  const openingRef = useRef(0);
  const [opening, setOpening] = useState(0);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const beginOpening = useCallback(() => setOpening(++openingRef.current), []);
  /** Whether what was open at `since` is still on screen. */
  const isStillOpen = useCallback(
    (since: number) => mountedRef.current && openingRef.current === since,
    [],
  );

  return { opening, openingRef, beginOpening, isStillOpen };
}

export type Opening = ReturnType<typeof useOpening>;

/**
 * State of the current opening: it reads as `initial` once another is opened.
 * The setter writes to whatever is open when it is called, so a late reply has
 * to check `isStillOpen` first.
 */
export function useOpeningState<T>(
  { opening, openingRef }: Opening,
  initial: T,
): [T, Dispatch<SetStateAction<T>>] {
  const initialRef = useRef(initial);
  const [state, setState] = useState({ opening, value: initial });

  const set = useCallback(
    (next: SetStateAction<T>) => {
      const at = openingRef.current;
      setState((current) => {
        const base = current.opening === at ? current.value : initialRef.current;
        const value = typeof next === "function" ? (next as (previous: T) => T)(base) : next;
        return current.opening === at && Object.is(value, current.value)
          ? current
          : { opening: at, value };
      });
    },
    [openingRef],
  );

  return [state.opening === opening ? state.value : initialRef.current, set];
}
