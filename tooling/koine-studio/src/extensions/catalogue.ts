// The local catalogue Studio ships (issue #1941): the repository's example extensions, bundled at build
// time. These are exactly the manifests ExtensionsValidationTests runs the compiler's validator over, so
// nothing here is re-validated. The remote registry index will add a second source of the same shape.
import type { GalleryEntry } from '@/extensions/gallery';

const manifests = import.meta.glob<GalleryEntry>('../../../../extensions/examples/*/koine-extension.json', {
  eager: true,
  import: 'default',
});

/** Every bundled extension, in id order. */
export const BUNDLED_CATALOGUE: readonly GalleryEntry[] = Object.values(manifests).sort((a, b) =>
  a.id < b.id ? -1 : a.id > b.id ? 1 : 0,
);
