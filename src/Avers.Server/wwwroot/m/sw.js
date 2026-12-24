// Только оболочка и шрифты. Ответы API и заголовки авторизации сюда не попадают.
const version = "avers-city-shell-2";
const assets = ["./", "map/map.js", "map/maplibre-gl.js", "map/maplibre-gl.css", "map/pmtiles.js", "map/basemaps.js"];
for (const font of ["Regular", "Medium", "Italic"])
  for (const range of ["0-255", "256-511", "1024-1279", "8192-8447"])
    assets.push(`map/fonts/${font}/${range}.pbf`);
const files = new Set(assets.map(path => new URL(path, self.registration.scope).href));

self.addEventListener("install", event => event.waitUntil((async () => {
  const cache = await caches.open(version);
  await cache.addAll([...files].map(url => new Request(url, { cache: "reload" })));
  await self.skipWaiting();
})()));

self.addEventListener("activate", event => event.waitUntil((async () => {
  await self.clients.claim();
  for (const key of await caches.keys())
    if (key.startsWith("avers-city-shell-") && key !== version) await caches.delete(key);
})()));

self.addEventListener("fetch", event => {
  const request = event.request;
  if (request.method !== "GET") return;
  const url = new URL(request.url);
  url.search = "";
  if (url.href === self.registration.scope + "index.html") url.href = self.registration.scope;
  if (!files.has(url.href)) return;
  event.respondWith((async () => {
    const saved = await (await caches.open(version)).match(url.href);
    if (!saved) return fetch(request);
    if (request.mode !== "navigate" && !url.pathname.endsWith("/map.js")) return saved;
    try {
      const current = await fetch(request, { signal: AbortSignal.timeout(3500) });
      if (current.ok) return current;
    } catch { /* Нет связи с офисом. */ }
    return saved;
  })());
});
