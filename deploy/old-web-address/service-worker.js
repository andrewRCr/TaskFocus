// replaces the offline worker a browser installed from this address. it removes itself and this address's offline copy, so
// the next visit or reload follows the redirect to the same page on the current address. pages already open keep running
// until then, so changes they haven't sent yet still reach the server.
self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(retire()));

async function retire() {
    // unregister first, so a failure clearing the copy still leaves the next visit to the redirect
    await self.registration.unregister();
    const keys = await caches.keys();
    await Promise.all(keys.map(key => caches.delete(key)));
}
