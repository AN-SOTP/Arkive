(() => {
  function apply(message) {
    const root = document.documentElement;
    root.dataset.theme = message.theme;
    for (const [name, colour] of Object.entries(message.colours)) root.style.setProperty('--' + name, colour);
    window.arkivePalette = message;
    window.dispatchEvent(new Event('palettechange'));
  }

  if (window.parent !== window && window.parent.arkiveEmbeddedHost) {
    const sync = () => { if (window.parent.arkivePalette) apply(window.parent.arkivePalette); };
    sync();
    window.parent.addEventListener('palettechange', sync);
    window.addEventListener('pagehide', () => window.parent.removeEventListener('palettechange', sync));
  } else {
    window.chrome?.webview?.addEventListener('message', ({ data }) => {
      if (data?.type === 'theme' && data.colours) apply(data);
    });
  }
})();
