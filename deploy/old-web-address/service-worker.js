// replaces the offline worker a browser installed from this address: it deletes this address's offline copy, removes
// itself and reloads open pages, which then follow the redirect to the current address
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(retire()));

async function retire() {
    await self.clients.claim();
    const keys = await caches.keys();
    await Promise.all(keys.map(key => caches.delete(key)));
    await self.registration.unregister();
    const pages = await self.clients.matchAll({ type: 'window' });
    // a page this worker can't reload follows the redirect on its next visit
    await Promise.all(pages.map(page => page.navigate(page.url).catch(() => undefined)));
}
