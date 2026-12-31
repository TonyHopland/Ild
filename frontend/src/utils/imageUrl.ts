/**
 * An address an `<img>` can show the blob from. An SVG gets a `data:` URL: opened by itself, a
 * `blob:` SVG is a page of ILD whose scripts can read its storage, a `data:` one cannot. Any other
 * type gets an object URL, which the caller revokes.
 */
export function imageUrl(blob: Blob): Promise<string> {
  if (blob.type.split(";")[0].trim().toLowerCase() !== "image/svg+xml") {
    return Promise.resolve(URL.createObjectURL(blob));
  }
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(reader.result as string);
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(blob);
  });
}
