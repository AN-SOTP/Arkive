import * as THREE from 'three';

// Only allocate a browser GPU context when a compatibility draw is requested.
export function createViewport(options, ratio = devicePixelRatio) {
  const canvas = options.canvas;
  let fallback;
  const viewport = {
    domElement: canvas, clippingPlanes: [], getPixelRatio: () => ratio,
    get usingWebGL() { return !!fallback; },
    setSize(w, h) {
      if (fallback) fallback.setSize(w, h, false);
      else {
        canvas.width = Math.floor(w * ratio);
        canvas.height = Math.floor(h * ratio);
      }
    },
    compatibility() {
      if (!fallback) {
        const width = canvas.width, height = canvas.height;
        fallback = new THREE.WebGLRenderer(options);
        fallback.setPixelRatio(ratio);
        fallback.setSize(width / ratio, height / ratio, false);
        viewport.onFallback?.(fallback);
      }
      return fallback;
    },
  };
  return new Proxy(viewport, {
    get(target, name) {
      if (name in target) return target[name];
      const backend = target.compatibility();
      const value = backend[name];
      return typeof value === 'function' ? value.bind(backend) : value;
    },
    set(target, name, value) {
      if (name in target || name === 'onFallback') target[name] = value;
      else target.compatibility()[name] = value;
      return true;
    },
  });
}

export const studio = { kind: 2, width: 1, height: 1, values: [0, 1, 0, 1, 0, 0], pixels: new Uint8Array(4) };

// Cubemap alpha is an HDR multiplier. A premultiplied canvas can lose most of the
// colour precision in dark texels. Read the original PNGs once when WebCodecs is available.
const cubePixels = new WeakMap();
export async function prepareCubePixels(texture, probeUrl) {
  const images = texture.images, width = images[0].width;
  if (probeUrl && width === 128) {
    try {
      const response = await fetch(probeUrl);
      if (!response.ok) throw new Error('Reflection data unavailable');
      const packed = new Uint8Array(await response.arrayBuffer());
      // GameEnvironmentCube stores six RGBA levels per face plus 3 x 9 float coefficients.
      const faceBytes = 21840 * 4, top = width * width * 4;
      if (packed.length === faceBytes * 6 + 27 * 4) {
        const pixels = new Uint8Array(top * 6);
        [0, 1, 4, 5, 2, 3].forEach((face, i) =>
          pixels.set(packed.subarray(face * faceBytes, face * faceBytes + top), i * top));
        cubePixels.set(texture, { width, pixels, packed });
        return;
      }
    } catch {
      // A missing sidecar still leaves the six ordinary faces.
    }
  }
  if (!globalThis.ImageDecoder || width > 256 || images.length !== 6 ||
      !images.every(face => face.src && face.width === width && face.height === width)) return;
  const stride = width * 4, bytes = stride * width;
  const pixels = new Uint8Array(bytes * 6);
  try {
    await Promise.all(images.map(async (face, i) => {
      const response = await fetch(face.src);
      if (!response.ok) throw new Error('Cubemap face unavailable');
      const decoder = new ImageDecoder({ type: 'image/png', data: await response.arrayBuffer(), colorSpaceConversion: 'none' });
      try {
        const { image } = await decoder.decode();
        try {
          await image.copyTo(pixels.subarray(i * bytes, (i + 1) * bytes), { format: 'RGBA', layout: [{ offset: 0, stride }] });
        } finally { image.close(); }
      } finally { decoder.close(); }
    }));
    cubePixels.set(texture, { width, pixels });
  } catch {
    // Older WebViews and non-PNG captures can still supply the original viewer's canvas path.
  }
}

export function environmentProbe(texture, rotation = 0, brightness = 1, horizon = 0, ground = [1, 0, 0]) {
  const cube = texture.isCubeTexture;
  const packed = cubePixels.get(texture);
  if (packed) return { kind: 3, width: packed.width, height: packed.width * 6,
    values: [rotation, brightness, horizon, ...ground], pixels: packed.pixels, reflection: packed.packed };
  const images = cube ? texture.images : [texture.image];
  const canvas = document.createElement('canvas');
  canvas.width = Math.min(cube ? 256 : 2048, images[0].width);
  canvas.height = cube ? canvas.width * 6 : Math.min(1536, images[0].height);
  const context = canvas.getContext('2d');
  const height = canvas.height / images.length;
  images.forEach((image, i) => context.drawImage(image, 0, i * height, canvas.width, height));
  const { width, data: pixels } = context.getImageData(0, 0, canvas.width, canvas.height);
  return { kind: cube ? 3 : 4, width, height: canvas.height, values: [rotation, brightness, horizon, ...ground], pixels };
}
