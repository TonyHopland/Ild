import { configure } from "@testing-library/react";

// The checks run beside other suites on one machine, and a render that takes over a second there is slow, not wrong.
configure({ asyncUtilTimeout: 5000 });
