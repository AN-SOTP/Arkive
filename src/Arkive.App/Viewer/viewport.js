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

export function environmentProbe(texture, rotation = 0, brightness = 1, horizon = 0, ground = [1, 0, 0]) {
  const cube = texture.isCubeTexture;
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
