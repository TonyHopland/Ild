import { useEffect, useState } from "react";
import { instanceService } from "../services/instance";

/** Whether to speak of other ILDs; false until the server has said it knows one. Asked only while `needed`. */
export function useHasOtherIlds(needed: boolean): boolean {
  const [others, setOthers] = useState(false);
  useEffect(() => {
    if (!needed) return;
    let active = true;
    instanceService
      .get()
      .then((instance) => active && setOthers(instance.hasOthers))
      .catch(() => {});
    return () => {
      active = false;
    };
  }, [needed]);
  return others;
}
