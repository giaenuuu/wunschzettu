/** The longest edge the server keeps (ImageStore.MaxEdge): more pixels only cost upload time. */
export const maxImageEdge = 1600;

/**
 * Shrinks a picture from the device to the size the server keeps, before it is uploaded. Phone photos are 12-48 MP,
 * often HEIC: shrunk here, the upload is a fraction of the size and the server has little to decode.
 * Small JPEG/PNG/WebP files go up unchanged. If the browser can't read the file (HEIC outside Safari), it goes up
 * as it is: the server reads HEIC and AVIF too.
 */
export async function shrinkImage(file: File): Promise<File> {
  let bitmap: ImageBitmap;
  try {
    // 'from-image' bakes the EXIF rotation in: the new file has no EXIF left to tell the server.
    bitmap = await createImageBitmap(file, { imageOrientation: 'from-image' });
  } catch {
    return file;
  }
  try {
    const scale = Math.min(1, maxImageEdge / Math.max(bitmap.width, bitmap.height));
    if (scale === 1 && ['image/jpeg', 'image/png', 'image/webp'].includes(file.type)) return file;

    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(bitmap.width * scale));
    canvas.height = Math.max(1, Math.round(bitmap.height * scale));
    const ctx = canvas.getContext('2d');
    if (!ctx) return file;
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    // PNG keeps transparency (product pictures); everything else becomes JPEG, which every browser can encode.
    const type = ['image/png', 'image/webp', 'image/gif'].includes(file.type) ? 'image/png' : 'image/jpeg';
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, type, 0.9));
    canvas.width = canvas.height = 0; // Safari frees canvas memory late; five big photos in a row add up
    if (!blob) return file;
    const name = file.name.replace(/\.[^.]*$/, '') + (type === 'image/png' ? '.png' : '.jpg');
    return new File([blob], name, { type });
  } finally {
    bitmap.close();
  }
}
