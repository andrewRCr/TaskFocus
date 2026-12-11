// replaces the offline worker a browser installed from this address: it deletes this address's offline copy, removes
// itself and sends open pages to the same page on the current address
const currentAddress = 'https://taskfocus.andrewcreekmore.dev';

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil(retire()));

async function retire() {
    await self.clients.claim();
    const keys = await caches.keys();
    await Promise.all(keys.map(key => caches.delete(key)));
    await self.registration.unregister();
    const pages = await self.clients.matchAll({ type: 'window' });
    // a page goes to the path, query and fragment it was opened at; one this worker can't move follows the redirect on
    // its next visit
    await Promise.all(pages.map(page => {
        const opened = new URL(page.url);
        return page.navigate(currentAddress + opened.pathname + opened.search + opened.hash).catch(() => undefined);
    }));
}
