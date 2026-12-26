const place = (url: string) =>
  url
    .trim()
    .toLowerCase()
    .replace(/^[a-z][a-z0-9+.-]*:\/\//, "")
    .replace(/^[^/@]*@/, "")
    .replace(/[?#].*$/, "")
    .replace(/^([^/:]+):(?!\d+(\/|$))\/?/, "$1/")
    .replace(/^ssh\.dev\.azure\.com\/v3\//, "dev.azure.com/")
    .replace("/_git/", "/")
    .replace(/%20/g, " ")
    .replace(/\/+$/, "")
    .replace(/\.git$/, "");

/**
 * Whether an edited clone URL seems to name another place than the repository's saved one. It only
 * decides whether to ask the person: what an address is, the server alone says.
 */
export function namesAnotherPlace(cloneUrl: string, savedUrl: string, savedAddress: string) {
  const edited = place(cloneUrl);
  return edited !== "" && edited !== place(savedUrl) && edited !== savedAddress;
}

/** Whether the address says nothing the clone URL above it does not. */
export function repeatsCloneUrl(cloneUrl: string, address: string) {
  return place(cloneUrl) === address.toLowerCase();
}
