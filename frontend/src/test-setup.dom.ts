import { configure } from "@testing-library/react";
import limits from "../test-limits.json";

configure({ asyncUtilTimeout: limits.waitTimeoutMs });
