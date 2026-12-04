/** The longest edge the server keeps (ImageStore.MaxEdge): more pixels only cost upload time. */
export const maxImageEdge = 1600;

/**
 * Decodes a picture for drawing on a canvas. An <img>, not createImageBitmap: iOS refuses bitmaps (and canvases) above
 * about 16 MP, and iPhones take 24-48 MP photos. naturalWidth/Height and drawImage follow the EXIF rotation in every
 * current browser. Rejects if the browser can't read the file (HEIC outside Safari).
 */
export async function loadImage(blob: Blob): Promise<HTMLImageElement> {
  const url = URL.createObjectURL(blob);
  try {
    const image = new Image();
    image.src = url;
    await image.decode();
    return image;
  } finally {
    URL.revokeObjectURL(url); // the decoded image stays usable
  }
}

/**
 * Shrinks a picture from the device to the size the server keeps, before it is uploaded. Phone photos are 12-48 MP
 * (Safari on iOS hands them over as full-size JPEG, often over 10 MB): shrunk here, the upload is a fraction of the size.
 * Small JPEG/PNG/WebP files go up unchanged. Anything that goes wrong sends the file as it is: the server takes up to
 * 30 MB and reads HEIC and AVIF too.
 */
export async function shrinkImage(file: File): Promise<File> {
  try {
    const image = await loadImage(file);
    const scale = Math.min(1, maxImageEdge / Math.max(image.naturalWidth, image.naturalHeight));
    if (scale === 1 && ['image/jpeg', 'image/png', 'image/webp'].includes(file.type)) return file;

    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
    canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
    const ctx = canvas.getContext('2d');
    if (!ctx) return file;
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(image, 0, 0, canvas.width, canvas.height);
    // PNG keeps transparency (product pictures); everything else becomes JPEG, which every browser can encode.
    const type = ['image/png', 'image/webp', 'image/gif'].includes(file.type) ? 'image/png' : 'image/jpeg';
    const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, type, 0.9));
    canvas.width = canvas.height = 0; // Safari frees canvas memory late; five big photos in a row add up
    if (!blob) return file;
    const name = file.name.replace(/\.[^.]*$/, '') + (type === 'image/png' ? '.png' : '.jpg');
    return new File([blob], name, { type });
  } catch {
    return file;
  }
}
