// Городская карта и адреса сохраняются вместе. Служебные точки запрашиваются только с сервера.
"use strict";

const Omsk = [73.37, 54.99];
let addressesLoading = false;
let cityAddresses = [], addressPoints = [], addressesUnavailable = false, listedAddresses = [], mapSearchTimer, mapSearchActive = false;
let addressGroups = [], groupsByAddress = new Map(), linkedHouses = new Set();
const mapAttribution = '© <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener">участники OpenStreetMap</a>';
let map = null, mapHouses = [], canPlace = false, mapSession = 0;
let cataloguePreparedAt, updateReceipt;
let mapLibraries;

let savedCity, savingCity = false;
function updateSaveButton() {
  $("map-save").disabled = savingCity;
  $("map-save").textContent = savingCity ? "Скачиваем карту…" : savedCity
    ? "Обновить · скачано " + new Date(savedCity.savedAt).toLocaleDateString("ru-RU") : "Скачать для работы без сети";
}

async function openMap(houseId, cityOnly = false) {
  const session = ++mapSession;
  show("map");
  $("map-note").textContent = "";
  try {
    const city = await cityPackage().catch(() => null);
    if (session !== mapSession) return;
    savedCity = city;
    if (cityOnly && !city) throw new Error("Сохранённая карта удалена. Войдите и скачайте её заново.");
    if (!cityOnly) {
      try { await loadMapHouses(session, city ? AbortSignal.timeout(4500) : undefined); }
      catch (err) {
        if (!city || session !== mapSession) throw err;
        cityOnly = true;
      }
    }
    if (session !== mapSession) return;
    $("houses-open").hidden = !token;
    $("logout").textContent = token ? "Выйти" : "К входу";
    document.querySelector(".map-legend").hidden = cityOnly;
    if (cityOnly) $("map-note").textContent = "Сохранённая карта города. Дома Аверса и заявки доступны при связи с сервером.";
    $("map-save").hidden = cityOnly || !navigator.serviceWorker || !window.indexedDB;
    updateSaveButton();
    if (!map) await createMap(session);
    if (session !== mapSession) return;
    updateHousePoints();
    if (houseId) focusHouse(houseId);
    map?.resize();
  } catch (err) {
    if (session !== mapSession) return;
    $("map-catalog").textContent = mapHouses.length ? "Доступны дома базы Аверса" : "Карта недоступна";
    $("map-admin-layer").textContent = "Не удалось открыть карту и прочитать адресный слой.";
    $("map-note").textContent = mapHouses.length
      ? "Карта недоступна на этом устройстве. Сведения о доме можно открыть через поиск по адресу."
      : err.message;
    if (houseId && mapHouses.length) focusHouse(houseId);
  }
}

async function downloadLayer(name, auth) {
  const response = await fetch("/api/mobile/map/" + name, {
    cache: "no-store", headers: { Authorization: "Bearer " + auth }
  });
  if (response.status !== 200 || response.redirected) throw new Error("Не удалось скачать карту целиком.");
  return response.blob();
}

$("map-save").onclick = async () => {
  if (savingCity || !token) return;
  const auth = token, session = mapSession;
  savingCity = true;
  updateSaveButton();
  $("map-saved").hidden = true;
  try {
    const registration = await navigator.serviceWorker.register("./sw.js");
    const worker = registration.installing || registration.waiting || registration.active;
    await new Promise((resolve, reject) => {
      const check = () => {
        if (worker.state !== "activated" && worker.state !== "redundant") return;
        worker.removeEventListener("statechange", check);
        if (worker.state === "activated") resolve();
        else reject(new Error("Не удалось сохранить файлы приложения."));
      };
      worker.addEventListener("statechange", check);
      check();
    });
    const [tiles, buildings] = await Promise.all([downloadLayer("tiles", auth), downloadLayer("buildings", auth)]);
    const file = new File([tiles], "city.pmtiles");
    const header = await new pmtiles.PMTiles(new pmtiles.FileSource(file)).getHeader();
    const layer = JSON.parse(await buildings.text());
    if (!header.tileDataLength || header.tileDataOffset + header.tileDataLength > file.size ||
        layer.type !== "FeatureCollection" || !Array.isArray(layer.features) ||
        !layer.features.some(f => f?.properties?.address && f.geometry?.coordinates))
      throw new Error("Неполная карта");
    if (auth !== token || session !== mapSession) return;
    await cityPackage({ file, buildings, savedAt: Date.now() });
    $("saved-city").hidden = false;
    if (session !== mapSession) return;
    closeMap();
    await openMap(null);
  } catch {
    if (session === mapSession) {
      $("map-saved").textContent = "Не удалось сохранить карту. Проверьте связь и свободное место.";
      $("map-saved").hidden = false;
    }
  } finally {
    savingCity = false;
    updateSaveButton();
  }
};

function closeMap() {
  mapSession++;
  savedCity = null;
  $("map-save").hidden = $("map-saved").hidden = true;
  $("logout").textContent = "Выйти";
  stopPlacing();
  popup?.remove();
  popup = null;
  map?.remove();
  map = null;
  mapHouses = [];
  cityAddresses = [];
  addressPoints = [];
  addressGroups = [];
  groupsByAddress.clear();
  linkedHouses.clear();
  addressesLoading = addressesUnavailable = false;
  mapSearchActive = false;
  clearTimeout(mapSearchTimer);
  canPlace = false;
  $("map-search").value = "";
  $("map-catalog").textContent = "Поиск по адресам города";
  $("map-missing").hidden = true;
  $("map-admin").hidden = true;
  $("map-admin").open = false;
  cataloguePreparedAt = updateReceipt = undefined;
  $("map-admin-layer").textContent = "";
  $("map-admin-update").textContent = "";
  listHouses([]);
}

function loadScript(src) {
  return new Promise((resolve, reject) => {
    const s = document.createElement("script");
    s.src = src;
    s.onload = resolve;
    s.onerror = () => reject(new Error("Не удалось загрузить карту с сервера."));
    document.head.append(s);
  });
}

async function createMap(session) {
  if (!mapLibraries) {
    document.head.append(Object.assign(document.createElement("link"), { rel: "stylesheet", href: "map/maplibre-gl.css" }));
    mapLibraries = Promise.all(["map/maplibre-gl.js", "map/pmtiles.js", "map/basemaps.js"].map(loadScript))
      .catch(err => { mapLibraries = null; throw err; });
  }
  await mapLibraries;
  if (session !== mapSession) return;
  // Новый вход — новый токен: архив карты подключается заново с ним.
  const protocol = new pmtiles.Protocol();
  maplibregl.removeProtocol("pmtiles");
  maplibregl.addProtocol("pmtiles", protocol.tile);
  const source = savedCity ? new pmtiles.FileSource(savedCity.file)
    : new pmtiles.FetchSource("/api/mobile/map/tiles", new Headers({ Authorization: "Bearer " + token }));
  const archive = new pmtiles.PMTiles(source);
  protocol.add(archive);

  let header = null;
  try { header = await archive.getHeader(); } catch { /* файла карты нет — показываем только точки домов */ }
  if (session !== mapSession) return;
  if (!header)
    $("map-note").textContent = "Карта города ещё не загружена на сервер, видны только точки домов. Как загрузить — в инструкции администратора (avers-map).";

  const base = header
    ? JSON.parse(JSON.stringify(basemaps.layers("protomaps", basemaps.namedFlavor("light"), { lang: "ru" })).replaceAll("Noto Sans ", ""))
        .map(l => { if (l.layout) delete l.layout["icon-image"]; return l; })
    : [{ id: "background", type: "background", paint: { "background-color": "#e8e4dc" } }];

  map = new maplibregl.Map({
    container: "map-canvas",
    center: header ? [header.centerLon, header.centerLat] : Omsk,
    zoom: header ? Math.max(header.centerZoom, 11) : 11,
    attributionControl: { compact: true },
    locale: {
      "NavigationControl.ZoomIn": "Приблизить",
      "NavigationControl.ZoomOut": "Отдалить",
      "ScaleControl.Meters": "м",
      "ScaleControl.Kilometers": "км"
    },
    style: {
      version: 8,
      glyphs: location.origin + "/m/map/fonts/{fontstack}/{range}.pbf",
      sources: header ? { protomaps: { type: "vector", url: "pmtiles://" + source.getKey(), attribution: mapAttribution } } : {},
      layers: base
    }
  });
  map.addControl(new maplibregl.NavigationControl({ showCompass: false }));
  map.addControl(new maplibregl.ScaleControl({ unit: "metric" }), "bottom-left");
  await new Promise(resolve => {
    map.once("load", resolve);
    map.once("remove", resolve);
  });
  if (session !== mapSession) return;

  map.addSource("houses", { type: "geojson", data: { type: "FeatureCollection", features: [] } });
  map.addLayer({
    id: "houses", type: "circle", source: "houses",
    paint: {
      "circle-radius": ["interpolate", ["linear"], ["zoom"], 11, 4, 17, 9],
      "circle-color": ["case", ["get", "fault"], "#c62828", "#2b5cb0"],
      "circle-stroke-color": "#fff", "circle-stroke-width": 1.5
    }
  });
  map.addLayer({
    id: "houses-labels", type: "symbol", source: "houses", minzoom: 15,
    layout: { "text-field": ["get", "address"], "text-font": ["Medium"], "text-size": 12, "text-offset": [0, 1.1], "text-anchor": "top" },
    paint: { "text-color": "#0a2f5c", "text-halo-color": "#fff", "text-halo-width": 1.5 }
  });
  map.on("click", onMapClick);
  map.on("click", "houses", e => placing || showPopup(mapHouses.find(h => h.id === e.features[0].properties.id)));
  map.on("mouseenter", "houses", () => map.getCanvas().style.cursor = "pointer");
  map.on("mouseleave", "houses", () => map.getCanvas().style.cursor = "");
  void loadBuildingAddresses(session);
}

async function loadBuildingAddresses(session) {
  addressesLoading = true;
  addressesUnavailable = false;
  $("map-catalog").textContent = "Загружаем адреса города…";
  $("map-admin-layer").textContent = "Читаем адресный слой…";
  searchMapAddresses();
  try {
    const response = savedCity ? new Response(savedCity.buildings)
      : await fetch("/api/mobile/map/buildings", { cache: "no-cache", headers: { Authorization: "Bearer " + token } });
    if (session !== mapSession) return;
    if (response.status === 401) { logout(); return; }
    if (response.ok) {
      const buildings = await response.json();
      if (session !== mapSession) return;
      indexBuildingAddresses(buildings.features ?? []);
      const metadata = buildings.avers;
      cataloguePreparedAt = metadata?.preparedAt;
      showUpdateResult();
      $("map-admin-layer").textContent = `Дата подготовки: ${catalogueDate(metadata?.preparedAt) || "не указана"}. Территория выгрузки: ${metadata?.coverage || "не указана"}. Адресов в поиске: ${cityAddresses.length.toLocaleString("ru")}.`;
      map.addSource("address-buildings", { type: "geojson", data: buildings, attribution: mapAttribution });
      map.addLayer({
        id: "address-buildings", type: "fill", source: "address-buildings", minzoom: 13,
        paint: { "fill-color": "#2b5cb0", "fill-opacity": 0.04 }
      }, "houses");
      map.addLayer({
        id: "address-labels", type: "symbol", source: "address-buildings", minzoom: 16,
        layout: {
          "text-field": ["get", "housenumber"], "text-font": ["Medium"],
          "text-size": ["interpolate", ["linear"], ["zoom"], 16, 11, 18, 13],
          "text-allow-overlap": false, "text-padding": 3
        },
        paint: { "text-color": "#334155", "text-halo-color": "#fff", "text-halo-width": 1.5 }
      }, "houses-labels");
      map.on("mouseenter", "address-buildings", () => map.getCanvas().style.cursor = "pointer");
      map.on("mouseleave", "address-buildings", () => map.getCanvas().style.cursor = "");
      map.on("mouseenter", "address-labels", () => map.getCanvas().style.cursor = "pointer");
      map.on("mouseleave", "address-labels", () => map.getCanvas().style.cursor = "");
    } else addressesUnavailable = true;
  } catch { if (session === mapSession) addressesUnavailable = true; }
  finally {
    if (session === mapSession) {
      addressesLoading = false;
      if (addressesUnavailable) $("map-admin-layer").textContent = "Сведения о слое недоступны.";
      $("map-catalog").textContent = addressesUnavailable ? "Справочник города недоступен" : `Адресов города: ${cityAddresses.length.toLocaleString("ru")}` + (savedCity ? " · на устройстве" : "");
      searchMapAddresses();
    }
  }
}

function catalogueDate(value) {
  if (typeof value !== "string") return "";
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "" : date.toLocaleString("ru-RU");
}

function showUpdateResult() {
  if (updateReceipt === undefined) return;
  let latest = updateReceipt;
  if (catalogueDate(cataloguePreparedAt) && (!latest || Date.parse(cataloguePreparedAt) > Date.parse(latest.finishedAt))) {
    latest = { finishedAt: cataloguePreparedAt, succeeded: true };
  }
  $("map-admin-update").textContent = latest
    ? `Последнее обновление: ${catalogueDate(latest.finishedAt)} · ${latest.succeeded ? "выполнено" : "не выполнено"}.`
    : "О последней попытке обновления нет сведений.";
}

async function loadUpdateStatus(session) {
  const line = $("map-admin-update");
  updateReceipt = undefined;
  line.textContent = "Читаем результат обновления…";
  try {
    const response = await fetch("/api/mobile/map/buildings/status", { cache: "no-store", headers: { Authorization: "Bearer " + token } });
    if (session !== mapSession) return;
    if (response.status === 401) { logout(); return; }
    if (response.status === 404) { updateReceipt = null; showUpdateResult(); return; }
    if (!response.ok) throw new Error();
    const result = await response.json();
    if (session !== mapSession) return;
    if (!catalogueDate(result.finishedAt) || typeof result.succeeded !== "boolean") {
      line.textContent = "Не удалось прочитать результат обновления.";
      return;
    }
    updateReceipt = result;
    showUpdateResult();
  } catch {
    if (session === mapSession) line.textContent = "Не удалось прочитать результат обновления.";
  }
}

async function loadMapHouses(session, signal) {
  const data = await api("/api/mobile/map/houses", signal);
  if (session !== mapSession) return;
  mapHouses = data.houses;
  linkMapHouses();
  canPlace = data.canPlace;
  $("map-admin").hidden = !data.canViewCatalogueStatus;
  if (data.canViewCatalogueStatus) void loadUpdateStatus(session);
  const missing = mapHouses.filter(h => h.latitude == null).length;
  $("map-missing").hidden = !canPlace || missing === 0;
  $("map-missing").textContent = `Дома без точки: ${missing}`;
  searchMapAddresses();
}

function updateHousePoints() {
  map?.getSource("houses")?.setData({
    type: "FeatureCollection",
    features: mapHouses.filter(h => h.latitude != null).map(h => ({
      type: "Feature",
      geometry: { type: "Point", coordinates: [h.longitude, h.latitude] },
      properties: { id: h.id, address: h.address.replace(/^ул\. /, "").replace(", д. ", " "), fault: h.hasOpenFault }
    }))
  });
}

const simple = s => s.toLowerCase().replaceAll("ё", "е").replace(/[.,]/g, " ").replace(/\s+/g, " ").trim();

const streetTypes = {
  ул: "улица", улица: "улица", проспект: "проспект", просп: "проспект", "пр-т": "проспект", "пр-кт": "проспект",
  пер: "переулок", переулок: "переулок", бульвар: "бульвар", бул: "бульвар", "б-р": "бульвар",
  пл: "площадь", площадь: "площадь", мкр: "микрорайон", микрорайон: "микрорайон"
};
const addressWords = new Set(["город", "омск", ...Object.keys(streetTypes)]);
function addressText(text) {
  return simple(text).replace(/(^|\s)г\s+(?=омск(?:\s|$))/g, "$1").replace(/№/g, " ").replace(/([а-яa-z])(\d)/g, "$1 $2")
    .replace(/(\d)([а-яa-z])/g, "$1 $2")
    .replace(/(^|\s)(?:дом|д)\s+(?=\d)/g, "$1")
    .split(" ").filter(word => word && !addressWords.has(word)).join(" ");
}
const streetText = text => addressText(text).replace(/(\d+)\s*-?\s*[яй](?=\s|$)/g, "$1");
const houseNumber = text => simple(text).replace(/корпус|корп/g, "к").replace(/строение|стр/g, "с").replace(/\s+/g, "");

const localityName = value => simple(value).replace(/^(?:г|город|с|село|п|поселок|рп|д|деревня)\s+/, "");

function addressEntry(address, center, house, suppliedLocality, suppliedNumber) {
  const suffix = ", " + suppliedNumber;
  const comma = suppliedNumber && address.endsWith(suffix) ? address.length - suffix.length : address.lastIndexOf(",");
  const streetAddress = comma < 0 ? address : address.slice(0, comma);
  const firstComma = streetAddress.indexOf(",");
  const prefix = firstComma < 0 ? "" : streetAddress.slice(0, firstComma).trim();
  const writtenLocality = prefix && (localityName(prefix) === localityName(suppliedLocality || "Омск")
    || /^(?:город|село|поселок|деревня|г\.|с\.|п\.)\s/i.test(prefix)) ? prefix : "";
  const streetName = writtenLocality ? streetAddress.slice(firstComma + 1) : streetAddress;
  const locality = suppliedLocality || writtenLocality;
  const label = locality && !writtenLocality ? locality + ", " + address : address;
  const street = streetText(locality + " " + streetName);
  const type = simple(streetName).split(" ").map(word => streetTypes[word]).find(Boolean) ?? "улица";
  const number = comma < 0 ? "" : houseNumber(addressText(address.slice(comma + 1)));
  const compact = street.replaceAll(" ", "");
  const key = type + "|" + streetText(streetName).replaceAll(" ", "") + "|" + number;
  return { address: label, center, house, locality, street, compact, number, full: addressText(label), key };
}

function buildingBounds(coordinates) {
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  function visit(values) {
    if (!Array.isArray(values)) return;
    if (typeof values[0] === "number" && typeof values[1] === "number") {
      const [x, y] = values;
      if (!Number.isFinite(x) || !Number.isFinite(y) || Math.abs(x) > 180 || Math.abs(y) > 90) return;
      minX = Math.min(minX, x); minY = Math.min(minY, y);
      maxX = Math.max(maxX, x); maxY = Math.max(maxY, y);
    } else for (const child of values) visit(child);
  }
  visit(coordinates);
  return minX === Infinity ? null : [minX, minY, maxX, maxY];
}

function indexBuildingAddresses(features) {
  const identities = new Map(), records = [], points = [], polygons = [];
  addressGroups = [];
  addressPoints = [];
  groupsByAddress = new Map();
  for (const feature of features) {
    const address = feature.properties?.address;
    const bounds = buildingBounds(feature.geometry?.coordinates);
    if (typeof address !== "string" || !address || !bounds) continue;
    const center = [(bounds[0] + bounds[2]) / 2, (bounds[1] + bounds[3]) / 2];
    const entry = addressEntry(address, center, null, feature.properties.locality, feature.properties.housenumber);
    feature.properties.housenumber ??= address.slice(address.lastIndexOf(",") + 1).trim().replace(/^д\.\s*/i, "");
    const identity = feature.properties.osm_source || JSON.stringify(feature.geometry);
    let group = identities.get(identity);
    if (!group) {
      group = { id: addressGroups.length, geometry: feature.geometry, labels: new Map() };
      identities.set(identity, group);
      addressGroups.push(group);
    }
    const record = { entry, group, feature, bounds };
    records.push(record);
    if (feature.geometry.type === "Point") {
      points.push(record);
      addressPoints.push(feature);
    } else {
      group.geometry = feature.geometry;
      polygons.push(record);
    }
  }
  // A separate address node belongs to a footprint only when exactly one building contains it.
  points.sort((a, b) => a.entry.center[0] - b.entry.center[0]);
  for (const { bounds, feature, group } of polygons) {
    let lo = 0, hi = points.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if (points[mid].entry.center[0] < bounds[0]) lo = mid + 1; else hi = mid;
    }
    for (let i = lo; i < points.length && points[i].entry.center[0] <= bounds[2]; i++) {
      const { group: node, entry: { center } } = points[i];
      if (node.geometry.type !== "Point" || center[1] < bounds[1] || center[1] > bounds[3]) continue;
      if (containsAddressPoint(feature.geometry, center)) {
        node.footprint = node.footprint === undefined || node.footprint === group ? group : null;
      }
    }
  }
  for (const { entry, group, feature } of records) {
    const building = group.footprint || group;
    feature.properties.aversGroup = building.id;
    entry.group = building;
    const previous = building.labels.get(entry.key);
    if (!previous || !previous.locality && entry.locality) building.labels.set(entry.key, entry);
    let matches = groupsByAddress.get(entry.key);
    if (!matches) groupsByAddress.set(entry.key, matches = new Set());
    matches.add(building);
  }
  cityAddresses = addressGroups.flatMap(group => [...group.labels.values()]);
  linkMapHouses();
}

function linkMapHouses() {
  linkedHouses = new Set();
  for (const group of addressGroups) group.house = undefined;
  for (const house of mapHouses) {
    const own = addressEntry(house.address, null, house);
    const groups = groupsByAddress.get(own.key);
    if (!groups) continue;
    const candidates = [...groups].filter(group => {
      if (house.latitude == null || house.longitude == null) {
        const locality = group.labels.get(own.key).locality;
        return locality && localityName(locality) === localityName(own.locality || "Омск");
      }
      const point = [house.longitude, house.latitude];
      return group.geometry.type === "Point" ? group.geometry.coordinates.every((v, i) => v === point[i])
        : containsAddressPoint(group.geometry, point);
    });
    if (candidates.length === 1) {
      const group = candidates[0];
      group.house = group.house === undefined ? house : null;
    }
  }
  for (const group of addressGroups) if (group.house) linkedHouses.add(group.house.id);
}

function listHouses(houses, note) {
  listedAddresses = houses.slice(0, 30);
  const list = $("map-results");
  list.replaceChildren();
  list.hidden = houses.length === 0 && !note;
  if (note) list.append(Object.assign(document.createElement("li"), { className: "muted", textContent: note }));
  if (houses.length > 30) list.append(Object.assign(document.createElement("li"), {
    className: "muted", textContent: `Показаны первые 30 из ${houses.length}. Уточните улицу и номер дома.`
  }));
  $("map-search").setAttribute("aria-expanded", String(!list.hidden));
  for (const h of listedAddresses) {
    const b = document.createElement("button");
    let label = h.address;
    if (h.ambiguous && h.center) label += " · " + h.center.slice().reverse().map(v => v.toFixed(5)).join(", ");
    if (h.ambiguous && h.house) label += " · дом Аверса";
    b.textContent = label + (h.latitude == null && !h.center ? " · нет на карте" : "");
    b.onclick = () => selectAddress(h);
    const li = document.createElement("li");
    li.append(b);
    list.append(li);
  }
}

function searchMapAddresses() {
  if (!mapSearchActive) return;
  const query = $("map-search").value;
  const text = addressText(query);
  if (!text) { listHouses([]); return; }
  const match = /(?:^|\s)(\d+\s*[а-яa-z]?(?:[/-]\d+\s*[а-яa-z]?)*(?:\s*(?:к|корпус|корп|строение|стр|с)\s*\d+\s*[а-яa-z]?)?)$/.exec(text);
  const number = match ? houseNumber(match[1]) : "";
  const words = streetText(match ? text.slice(0, match.index) : text).split(" ").filter(Boolean);
  const asksForOmsk = simple(query).split(" ").includes("омск");
  const matches = entry => (!asksForOmsk || !entry.locality || simple(entry.locality).split(" ").includes("омск")) &&
    (entry.full === text || words.every(word => /^\d+$/.test(word)
    ? (" " + entry.street + " ").includes(" " + word + " ") : entry.compact.includes(word)) && (!number ||
    entry.number.startsWith(number) && !/\d/.test(entry.number.charAt(number.length))));
  const rows = cityAddresses.filter(matches).map(entry => ({ ...entry, house: entry.group.house }));
  for (const h of mapHouses) {
    if (linkedHouses.has(h.id)) continue;
    const entry = addressEntry(h.address, h.latitude == null ? null : [h.longitude, h.latitude], h);
    if (matches(entry)) rows.push(entry);
  }
  const labels = new Set(), keys = new Set(), duplicates = new Set(), ambiguousKeys = new Set();
  for (const row of rows) {
    const label = row.key + "|" + localityName(row.locality);
    if (keys.has(row.key)) ambiguousKeys.add(row.key);
    if (labels.has(label)) duplicates.add(label);
    keys.add(row.key);
    labels.add(label);
  }
  for (const row of rows) row.ambiguous = duplicates.has(row.key + "|" + localityName(row.locality)) || !row.locality && ambiguousKeys.has(row.key);
  rows.sort((a, b) => Number(b.number === number) - Number(a.number === number)
    || a.address.localeCompare(b.address, "ru", { numeric: true }));
  const note = addressesLoading ? "Загружаются адреса города…" : addressesUnavailable
    ? "Адресный справочник города недоступен. Доступны дома Аверса; обратитесь к администратору."
    : rows.length > 1 ? "Выберите нужный дом в списке." : rows.length ? "" : "Ничего не найдено. Проверьте улицу и номер дома.";
  listHouses(rows, note);
}

$("map-search").oninput = () => {
  mapSearchActive = true;
  clearTimeout(mapSearchTimer);
  mapSearchTimer = setTimeout(searchMapAddresses, 150);
};

function selectAddress(entry) {
  mapSearchActive = false;
  listHouses([]);
  const house = entry.house ?? (entry.id ? entry : null);
  if (house?.latitude != null || !entry.center) { if (house) focusHouse(house.id); return; }
  if (!map?.getSource("houses")) {
    if (house) openHouse(house.id, true);
    else $("map-note").textContent = entry.address + ". Карта недоступна на этом устройстве.";
    return;
  }
  map.flyTo({ center: entry.center, zoom: Math.max(map.getZoom(), 17) });
  showAddressPopup(entry.address, entry.center, house);
}

$("map-search").addEventListener("keydown", e => {
  if (e.key === "Enter" && !e.isComposing) {
    clearTimeout(mapSearchTimer);
    searchMapAddresses();
    if (listedAddresses.length) {
      e.preventDefault();
      if (listedAddresses.length === 1 && !addressesLoading) selectAddress(listedAddresses[0]);
      else $("map-results").querySelector("button")?.focus();
    }
  }
  if (e.key === "Escape") { mapSearchActive = false; listHouses([]); }
});

$("map-missing").onclick = () => {
  mapSearchActive = false;
  listHouses(mapHouses.filter(h => h.latitude == null), "Нажмите дом, затем место на карте, где он стоит.");
};

function focusHouse(id) {
  const h = mapHouses.find(x => x.id === id);
  if (!h) return;
  if (!map?.getSource("houses")) {
    openHouse(id, true);
    return;
  }
  if (h.latitude == null) {
    if (canPlace) startPlacing(h);
    else $("map-note").textContent = `Дом «${h.address}» ещё не отмечен на карте. Отметить его может главный инженер или администратор.`;
    return;
  }
  map.flyTo({ center: [h.longitude, h.latitude], zoom: Math.max(map.getZoom(), 16) });
  showPopup(h);
}

let popup = null;
function showPopup(h) {
  popup?.remove();
  const box = document.createElement("div");
  box.append(Object.assign(document.createElement("b"), { textContent: h.address }));
  if (h.hasOpenFault) box.append(Object.assign(document.createElement("div"), { className: "fault-note", textContent: "Есть неустранённая неисправность" }));
  const card = Object.assign(document.createElement("button"), { textContent: "Сведения о доме" });
  card.onclick = () => openHouse(h.id, true);
  box.append(card);
  if (canPlace) {
    const move = Object.assign(document.createElement("button"), { textContent: "Перенести точку" });
    move.onclick = () => startPlacing(h);
    box.append(move);
  }
  popup = new maplibregl.Popup({ offset: 10, maxWidth: "260px" }).setLngLat([h.longitude, h.latitude]).setDOMContent(box).addTo(map);
}

let placing = null;
function startPlacing(h) {
  popup?.remove();
  placing = h;
  $("map-note").textContent = `Нажмите на карте место дома «${h.address}». Отмена — кнопка Esc или снова поиск.`;
  map.getCanvas().style.cursor = "crosshair";
}

function stopPlacing() {
  placing = null;
  if (map) map.getCanvas().style.cursor = "";
}

document.addEventListener("keydown", e => { if (e.key === "Escape" && placing) { stopPlacing(); $("map-note").textContent = ""; } });
$("map-search").addEventListener("focus", () => {
  if (placing) { stopPlacing(); $("map-note").textContent = ""; }
  mapSearchActive = true;
  searchMapAddresses();
});

function showBuildingAddress(e) {
  if (map.queryRenderedFeatures(e.point, { layers: ["houses"] }).length) return;
  const addressed = map.getLayer("address-buildings")
    ? map.queryRenderedFeatures(e.point, { layers: ["address-labels", "address-buildings"] })[0] : null;
  const building = addressed ?? map.queryRenderedFeatures(e.point).find(f => f.sourceLayer === "buildings");
  if (!building) return;
  const groups = new Set();
  if (addressed) {
    const group = addressGroups[addressed.properties.aversGroup];
    if (group) groups.add(group);
  } else {
    for (const point of addressPoints) {
      if (containsAddressPoint(building.geometry, point.geometry.coordinates)) groups.add(addressGroups[point.properties.aversGroup]);
    }
  }
  const labels = new Set(), houses = new Set();
  for (const group of groups) {
    for (const entry of group.labels.values()) labels.add(entry.address);
    if (group.house) houses.add(group.house);
  }
  const address = [...labels].join("; ") || addressed?.properties.address;
  const number = building.properties?.addr_housenumber;
  showAddressPopup(address || (number ? "Дом № " + number : "Здание"), e.lngLat, houses.size === 1 ? [...houses][0] : null,
    address ? "" : addressesLoading ? "Адреса зданий загружаются… Нажмите ещё раз." : "Полный адрес отсутствует в загруженных данных.");
}

function containsAddressPoint(geometry, point) {
  function inRing(ring) {
    let inside = false;
    for (let i = 0, j = ring.length - 1; i < ring.length; j = i++) {
      const [x, y] = point, [xi, yi] = ring[i], [xj, yj] = ring[j];
      const cross = (x - xi) * (yj - yi) - (y - yi) * (xj - xi);
      if (Math.abs(cross) < 1e-12 && x >= Math.min(xi, xj) && x <= Math.max(xi, xj)
        && y >= Math.min(yi, yj) && y <= Math.max(yi, yj)) return true;
      if ((yi > y) !== (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
    }
    return inside;
  }
  const polygons = geometry?.type === "Polygon" ? [geometry.coordinates]
    : geometry?.type === "MultiPolygon" ? geometry.coordinates : [];
  return polygons.some(rings => inRing(rings[0]) && !rings.slice(1).some(inRing));
}

function showAddressPopup(address, point, house, note) {
  const box = document.createElement("div");
  box.append(Object.assign(document.createElement("b"), { textContent: address }));
  if (note) box.append(Object.assign(document.createElement("div"), { textContent: note }));
  if (house) {
    const card = Object.assign(document.createElement("button"), { textContent: "Сведения о доме" });
    card.onclick = () => openHouse(house.id, true);
    box.append(card);
  }
  popup?.remove();
  popup = new maplibregl.Popup({ maxWidth: "280px" }).setLngLat(point).setDOMContent(box).addTo(map);
}

function onMapClick(e) {
  if (!placing) { showBuildingAddress(e); return; }
  const h = placing;
  const session = mapSession;
  stopPlacing();
  if (!confirm(`Поставить дом «${h.address}» в это место?`)) { $("map-note").textContent = ""; return; }
  fetch(`/api/mobile/map/houses/${h.id}`, {
    method: "PUT",
    headers: { Authorization: "Bearer " + token, "Content-Type": "application/json" },
    body: JSON.stringify({ latitude: e.lngLat.lat, longitude: e.lngLat.lng })
  }).then(async r => {
    if (session !== mapSession) return;
    if (r.status === 401) { logout(); return; }
    if (r.status === 403) throw new Error("Ставить дома на карту может главный инженер или администратор.");
    if (!r.ok) throw new Error("Ошибка сервера: " + r.status);
    await loadMapHouses(session);
    if (session !== mapSession) return;
    updateHousePoints();
    $("map-note").textContent = `Дом «${h.address}» отмечен на карте.`;
    showPopup(mapHouses.find(x => x.id === h.id));
  }).catch(err => { if (session === mapSession) $("map-note").textContent = err.message; });
}
