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

/** Whether the address says nothing the clone URL above it does not. */
export function repeatsCloneUrl(cloneUrl: string, address: string) {
  return place(cloneUrl) === address.toLowerCase();
}
