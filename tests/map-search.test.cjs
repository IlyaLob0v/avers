const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const source = fs.readFileSync(path.join(__dirname, '../src/Avers.Server/wwwroot/m/map/map.js'), 'utf8');

test('Открытие карты сохраняет загрузчик списка домов мобильной страницы', () => {
  const loadDirectory = () => 'directory';
  const context = vm.createContext({ loadHouses: loadDirectory,
    $: () => ({ addEventListener() {} }), document: { addEventListener() {} } });
  vm.runInContext(source, context);
  assert.equal(context.loadHouses, loadDirectory);
});

function building(address, longitude = 73.4, latitude = 55) {
  return { type: 'Feature', properties: { address }, geometry: { type: 'Polygon', coordinates: [[
    [longitude, latitude], [longitude + .002, latitude], [longitude + .002, latitude + .002],
    [longitude, latitude + .002], [longitude, latitude]
  ]] } };
}

function browser(features, houses = [], response) {
  class Element {
    constructor(tagName) { this.tagName = tagName; this.children = []; this.value = ''; this.textContent = ''; this.hidden = true; this.events = {}; }
    append(...nodes) { this.children.push(...nodes); }
    replaceChildren(...nodes) { this.children = nodes; }
    addEventListener(name, action) { this.events[name] = action; }
    setAttribute(name, value) { this[name] = value; }
    querySelector(tag) { return this.children.flatMap(li => li.children).find(child => child.tagName === tag); }
    focus() { this.focused = true; }
  }
  const elements = new Map();
  const context = vm.createContext({
    console,
    $: id => { if (!elements.has(id)) elements.set(id, new Element(id)); return elements.get(id); },
    document: { addEventListener() {}, createElement: tag => new Element(tag), head: new Element('head') },
    setTimeout: action => { action(); return 1; }, clearTimeout() {},
    fetch: response ?? (async () => ({ ok: true, json: async () => ({ type: 'FeatureCollection', features }) })),
    token: 'учебный токен', houses,
    api: async () => ({ houses, canPlace: false }),
    openHouse(id) { context.openedHouse = id; },
    logout() { context.signedOut = true; },
    maplibregl: { Popup: class {
      constructor() { context.lastPopup = this; }
      remove() {} setLngLat(point) { this.point = point; return this; }
      setDOMContent(box) { this.box = box; return this; } addTo() { return this; }
    } },
    fakeMap: {
      addSource() {}, addLayer(layer) { (context.layers ??= []).push(layer); }, on() {}, remove() {}, getCanvas: () => ({ style: {} }),
      getLayer: () => true, getSource: () => ({ setData() {} }), getZoom: () => 12,
      flyTo(options) { context.destination = options; },
      queryRenderedFeatures: (_, options) => options?.layers?.[0] === 'houses' ? []
        : [{ properties: { address: 'улица Ильичёва, 4А' } }]
    }
  });
  vm.runInContext(source, context);
  vm.runInContext('map = fakeMap; mapHouses = houses;', context);
  return {
    context, elements,
    load: () => vm.runInContext('loadBuildingAddresses(mapSession)', context),
    search(query) { const input = context.$('map-search'); input.value = query; input.oninput(); },
    buttons: () => context.$('map-results').children.flatMap(li => li.children).filter(e => e.tagName === 'button'),
    note: () => context.$('map-results').children.map(e => e.textContent).join(' ')
  };
}

test('Администратор видит данные загруженного слоя отдельно от неудачной попытки обновления', async () => {
  const page = browser([], [], async url => ({ ok: true, json: async () => url.endsWith('/status')
    ? { succeeded: false, finishedAt: '2026-12-01T04:30:00Z' }
    : { features: [building('Братская, 18')], avers: { coverage: 'Калачинск', preparedAt: '2026-11-15T00:00:00Z' } } }));
  page.context.api = async () => ({ houses: [], canViewCatalogueStatus: true });
  await vm.runInContext('loadMapHouses(mapSession)', page.context);
  await page.load();
  assert.equal(page.context.$('map-admin').hidden, false);
  assert.match(page.context.$('map-admin-layer').textContent, /Калачинск/);
  assert.ok(page.context.$('map-admin-layer').textContent.includes(new Date('2026-11-15T00:00:00Z').toLocaleString('ru-RU')));
  assert.match(page.context.$('map-admin-update').textContent, /не выполнено/i);
  vm.runInContext('closeMap()', page.context);
  assert.equal(page.context.$('map-admin').hidden, true);
});

test('Установленный после ошибки слой подтверждает успешное обновление', async () => {
  const page = browser([], [], async url => ({ ok: true, json: async () => url.endsWith('/status')
    ? { succeeded: false, finishedAt: '2026-12-01T04:30:00Z' }
    : { features: [building('Братская, 18')], avers: { preparedAt: '2026-12-01T04:30:00.500Z' } } }));
  page.context.api = async () => ({ houses: [], canViewCatalogueStatus: true });
  await vm.runInContext('loadMapHouses(mapSession)', page.context);
  await page.load();
  assert.match(page.context.$('map-admin-update').textContent, /· выполнено/);
});

test('Старый адресный слой остаётся доступен без вымышленной даты', async () => {
  const page = browser([], [], async url => url.endsWith('/status') ? { ok: false, status: 404 }
    : { ok: true, json: async () => ({ features: [building('Братская, 18')] }) });
  page.context.api = async () => ({ houses: [], canViewCatalogueStatus: true });
  await vm.runInContext('loadMapHouses(mapSession)', page.context);
  await page.load();
  assert.match(page.context.$('map-admin-layer').textContent, /не указана/);
  assert.match(page.context.$('map-admin-update').textContent, /нет сведений/i);
  assert.match(page.context.$('map-catalog').textContent, /1/);
});

test('Находит городской адрес вне базы Аверса и перемещает карту к зданию', async () => {
  const page = browser([building('улица Ильичёва, 4А')]);
  await page.load();
  page.search('г. Омск, ул. Ильичева, д. 4А');
  const buttons = page.buttons();
  assert.equal(buttons.length, 1);
  assert.equal(buttons[0].textContent, 'улица Ильичёва, 4А');
  buttons[0].onclick();
  assert.ok(Math.abs(page.context.destination.center[0] - 73.401) < 1e-8);
  assert.ok(Math.abs(page.context.destination.center[1] - 55.001) < 1e-8);
  assert.equal(page.context.lastPopup.box.children[0].textContent, 'улица Ильичёва, 4А');
  assert.equal(page.context.lastPopup.box.children.length, 1);
});

test('Адрес отдельной точки доступен для поиска, подписи номера и выбора на карте', async () => {
  const feature = { type: 'Feature', properties: { address: 'улица Тестовая, 12 корпус 2' },
    geometry: { type: 'Point', coordinates: [73.4, 55] } };
  const page = browser([feature]);
  await page.load();
  page.search('тестовая 12 к2');
  assert.equal(page.buttons().length, 1);
  page.buttons()[0].onclick();
  assert.equal(page.context.destination.center[0], 73.4);
  assert.equal(page.context.destination.center[1], 55);
  assert.equal(page.context.lastPopup.box.children[0].textContent, feature.properties.address);
  assert.equal(feature.properties.housenumber, '12 корпус 2');
  assert.equal(page.context.layers.find(layer => layer.id === 'address-labels').minzoom, 16);
});

test('Адресная точка относится только к содержащему её зданию; двор и соседний дом исключены', async () => {
  const points = [[73.401, 55.001], [73.405, 55.005], [73.41, 55.01]].map((coordinates, i) => ({
    type: 'Feature', properties: { address: `улица Тестовая, ${i + 1}` }, geometry: { type: 'Point', coordinates }
  }));
  const page = browser(points);
  await page.load();
  const shell = building('', 73.4, 55).geometry.coordinates[0].map(([x, y]) => [73.4 + (x - 73.4) * 4, 55 + (y - 55) * 4]);
  const hole = building('', 73.404, 55.004).geometry.coordinates[0];
  page.context.fakeMap.queryRenderedFeatures = (_, options) => options ? []
    : [{ sourceLayer: 'buildings', properties: {}, geometry: { type: 'Polygon', coordinates: [shell, hole] } }];
  vm.runInContext('showBuildingAddress({ point: {}, lngLat: [73.401, 55.001] })', page.context);
  assert.equal(page.context.lastPopup.box.children[0].textContent, 'улица Тестовая, 1');
  vm.runInContext('closeMap()', page.context);
  assert.equal(vm.runInContext('addressPoints.length', page.context), 0);
});

test('Несколько подтверждённых адресов одного здания показываются вместе', async () => {
  const features = [1, 2].map(i => ({ type: 'Feature', properties: { address: `улица Тестовая, ${i}` },
    geometry: { type: 'Point', coordinates: [73.401, 55.001] } }));
  const page = browser(features);
  await page.load();
  page.context.fakeMap.queryRenderedFeatures = (_, options) => options ? []
    : [{ ...building(''), sourceLayer: 'buildings' }];
  vm.runInContext('showBuildingAddress({ point: {}, lngLat: [73.401, 55.001] })', page.context);
  assert.equal(page.context.lastPopup.box.children[0].textContent, 'улица Тестовая, 1; улица Тестовая, 2');
});

test('Часть улицы, буква, дробь и корпус в номере дома; 4 не превращается в 40', async () => {
  const page = browser([building('улица Ильичёва, 4А'), building('улица Ильичёва, 40'),
    building('улица Ильичёва, 4/2'), building('улица Ильичёва, 4 корпус 1')]);
  await page.load();
  page.search('ильич 4');
  assert.equal(page.buttons().length, 3);
  page.search('Ильичёва 4/2');
  assert.equal(page.buttons().length, 1);
  assert.match(page.buttons()[0].textContent, /4\/2$/);
  page.search('ильичева 4 к 1');
  assert.equal(page.buttons().length, 1);
  assert.match(page.buttons()[0].textContent, /корпус 1$/);
});

test('Сохраняет собственную точку Аверса и убирает дубли городского адреса', async () => {
  const page = browser([building('Омск, улица Ильичёва, 4А'), building('улица Ильичёва, 4А')],
    [{ id: 7, address: 'ул. Ильичёва, д. 4А', latitude: 55.0005, longitude: 73.4005 }]);
  await page.load();
  page.search('ильичева 4а');
  assert.equal(page.buttons().length, 1);
  page.buttons()[0].onclick();
  assert.equal(page.context.destination.center[0], 73.4005);
  assert.equal(page.context.lastPopup.box.children[1].textContent, 'Сведения о доме');
});

test('Одноимённые дома с разными координатами остаются в списке до выбора, включая собственную точку', async () => {
  const first = building('улица Ленина, 44', 73.3), second = building('улица Ленина, 44', 73.5);
  const house = { id: 8, address: 'ул. Ленина, д. 44', latitude: 55.1, longitude: 73.2 };
  const page = browser([first, second], [house]);
  await page.load();
  page.search('ленина 44');
  assert.equal(page.buttons().length, 3);
  assert.ok(page.buttons().some(b => b.textContent.includes('73.50100')));
  const own = page.buttons().find(b => b.textContent.includes('дом Аверса'));
  assert.ok(own.textContent.includes('73.20000'));
  page.context.$('map-search').events.keydown({ key: 'Enter', preventDefault() {} });
  assert.equal(page.context.destination, undefined);
  assert.ok(page.buttons()[0].focused);
  own.onclick();
  assert.equal(page.context.destination.center[0], 73.2);
});

test('Выбор населённого пункта и второй адрес ведут к правильному дому и карточке', async () => {
  const primary = building('Ленинградская площадь, 2');
  const node = { type: 'Feature', properties: { address: 'улица Ленина, 44', osm_source: 'node/10' },
    geometry: { type: 'Point', coordinates: [73.401, 55.001] } };
  const rural = building('улица Ленина, 44', 73.5);
  primary.properties.locality = node.properties.locality = 'Омск';
  rural.properties.locality = 'Пушкино';
  const house = { id: 8, address: 'ул. Ленина, д. 44', latitude: 55.001, longitude: 73.401 };
  const page = browser([primary, node, rural], [house]);
  await page.load();
  page.search('ленина 44');
  assert.deepEqual(page.buttons().map(b => b.textContent), ['Омск, улица Ленина, 44', 'Пушкино, улица Ленина, 44']);
  page.search('г. Омск, Ленина 44');
  assert.equal(page.buttons().length, 1);
  page.search('Пушкино Ленина 44');
  page.buttons()[0].onclick();
  assert.equal(page.context.lastPopup.box.children.length, 1);
  page.search('ленинградская 2');
  page.buttons()[0].onclick();
  page.context.lastPopup.box.children[1].onclick();
  assert.equal(page.context.openedHouse, 8);
  page.context.fakeMap.queryRenderedFeatures = (_, options) => options?.layers[0] === 'houses' ? [] : [primary];
  vm.runInContext('showBuildingAddress({ point: {}, lngLat: [73.401, 55.001] })', page.context);
  assert.match(page.context.lastPopup.box.children[0].textContent, /Ленинградская площадь, 2; Омск, улица Ленина, 44/);
  page.context.openedHouse = null;
  page.context.lastPopup.box.children[1].onclick();
  assert.equal(page.context.openedHouse, 8);
});

test('Второй адрес одного OSM-объекта связан с карточкой при загрузке точки раньше контура', async () => {
  const primary = building('2-я улица Челюскинцев, 21');
  primary.properties.osm_source = 'way/31';
  const alias = { type: 'Feature', properties: { address: 'Авангардная улица, 12', osm_source: 'way/31' },
    geometry: { type: 'Point', coordinates: [73.401, 55.001] } };
  const page = browser([alias, primary], [{ id: 1, address: 'ул. Авангардная, д. 12', latitude: 55.001, longitude: 73.401 }]);
  await page.load();
  page.search('челюскинцев 21');
  page.buttons()[0].onclick();
  page.context.lastPopup.box.children[1].onclick();
  assert.equal(page.context.openedHouse, 1);
});

test('Неотмеченный дом нельзя привязать к произвольной одноимённой точке', async () => {
  const house = { id: 1, address: 'ул. Ленина, д. 44', latitude: null, longitude: null };
  const page = browser([building('улица Ленина, 44', 73.3), building('улица Ленина, 44', 73.5)], [house]);
  await page.load();
  page.search('ленина 44');
  assert.equal(page.buttons().length, 3);
  assert.ok(page.buttons().some(b => b.textContent.includes('нет на карте')));
  page.buttons().find(b => !b.textContent.includes('нет на карте')).onclick();
  assert.equal(page.context.lastPopup.box.children.length, 1);
});

test('Повторяет запрос после загрузки адресов, введённых пользователем заранее', async () => {
  let complete;
  const response = new Promise(resolve => { complete = resolve; });
  const page = browser([], [], () => response);
  const loading = page.load();
  page.search('ильичева 4а');
  assert.match(page.note(), /Загружаются адреса/);
  complete({ ok: true, json: async () => ({ type: 'FeatureCollection', features: [building('улица Ильичёва, 4А')] }) });
  await loading;
  assert.equal(page.buttons().length, 1);
});

test('Ограничивает список, поясняет лимит и не ищет 10 как часть 100', async () => {
  const page = browser(Array.from({ length: 40 }, (_, i) => building(`улица Тестовая, ${i + 1}`)));
  await page.load();
  page.search('тестовая');
  assert.equal(page.buttons().length, 30);
  assert.match(page.note(), /40/);
  page.search('тестовая 10');
  assert.equal(page.buttons().length, 1);
  page.search('');
  assert.equal(page.context.$('map-results').hidden, true);
});

test('Удаляет только плашку источника у адреса здания', () => {
  const page = browser([]);
  vm.runInContext('showBuildingAddress({ point: {}, lngLat: [73.4, 55] })', page.context);
  assert.equal(page.context.lastPopup.box.children.length, 1);
  assert.equal(page.context.lastPopup.box.children[0].textContent, 'улица Ильичёва, 4А');
});

test('Выбор по Enter закрывает подсказки; фокус снова открывает поиск', async () => {
  const page = browser([building('улица Ильичёва, 4А')]);
  await page.load();
  page.search('ильичева 4а');
  let prevented = false;
  page.context.$('map-search').events.keydown({ key: 'Enter', preventDefault() { prevented = true; } });
  assert.equal(prevented, true);
  assert.equal(page.context.$('map-results').hidden, true);
  assert.ok(page.context.destination);
  page.context.$('map-search').events.focus();
  assert.equal(page.context.$('map-results').hidden, false);
});

test('Загрузка города после выбора не раскрывает список повторно', async () => {
  let complete;
  const page = browser([], [{ id: 7, address: 'ул. Ильичёва, д. 4А', latitude: 55, longitude: 73.4 }],
    () => new Promise(resolve => { complete = resolve; }));
  const loading = page.load();
  page.search('ильичева 4а');
  page.buttons()[0].onclick();
  complete({ ok: true, json: async () => ({ type: 'FeatureCollection', features: [building('улица Ильичёва, 4А')] }) });
  await loading;
  assert.equal(page.context.$('map-results').hidden, true);
});

test('Выход во время загрузки не возвращает адреса старого сеанса', async () => {
  let complete;
  const page = browser([], [], () => new Promise(resolve => { complete = resolve; }));
  const loading = page.load();
  vm.runInContext('closeMap()', page.context);
  complete({ ok: true, json: async () => ({ type: 'FeatureCollection', features: [building('улица Ильичёва, 4А')] }) });
  await loading;
  page.search('ильичева 4а');
  assert.equal(page.buttons().length, 0);
});

test('Сообщает о недоступном городском справочнике, сохраняя поиск Аверса', async () => {
  const page = browser([], [{ id: 7, address: 'ул. Ильичёва, д. 4А', latitude: 55, longitude: 73.4 }],
    async () => ({ ok: false, status: 404 }));
  await page.load();
  page.search('ильичева 4а');
  assert.equal(page.buttons().length, 1);
  assert.match(page.note(), /недоступен/);
});

test('Различает номера улиц, находит слитный адрес и составной номер', async () => {
  const page = browser([building('1-я Северная улица, 15'), building('11-я Северная улица, 15'),
    building('улица 10 лет Октября, 12-14')]);
  await page.load();
  page.search('1 Северная 15');
  assert.equal(page.buttons().length, 1);
  page.search('10летоктября12-14');
  assert.equal(page.buttons().length, 1);
});

test('Неотмеченный дом Аверса находится по зданию без записи новых координат', async () => {
  const house = { id: 7, address: 'ул. Ильичёва, д. 4А', latitude: null, longitude: null };
  const feature = building('улица Ильичёва, 4А');
  feature.properties.locality = 'Омск';
  const page = browser([feature], [house]);
  await page.load();
  page.search('ильичева4а');
  assert.equal(page.buttons().length, 1);
  page.buttons()[0].onclick();
  assert.ok(page.context.destination);
  assert.equal(house.latitude, null);
  assert.equal(page.context.lastPopup.box.children[1].textContent, 'Сведения о доме');
});

test('Один адрес без населённого пункта не определяет место дома Аверса', async () => {
  const house = { id: 7, address: 'ул. Ильичёва, д. 4А', latitude: null, longitude: null };
  const page = browser([building('улица Ильичёва, 4А')], [house]);
  await page.load();
  page.search('ильичева4а');
  assert.equal(page.buttons().length, 2);
  assert.ok(page.buttons().some(button => button.textContent.includes('нет на карте')));
});

test('Ищет адрес в конце каталога из 56 тысяч зданий', async () => {
  const page = browser(Array.from({ length: 56000 }, (_, i) => building(`улица Тестовая, ${i + 1}`)));
  await page.load();
  page.search('тестовая 56000');
  assert.equal(page.buttons().length, 1);
  assert.equal(page.buttons()[0].textContent, 'улица Тестовая, 56000');
});

test('Не теряет букву Г и разные улицы с одинаковым названием', async () => {
  const page = browser([building('бульвар Победы, 5'), building('улица Победы, 5'),
    building('улица Серова, 8Г'), building('улица Серова, 8'),
    building('4-я Путевая улица, 4Я'), building('4-я Путевая улица, 4')]);
  await page.load();
  page.search('победы 5');
  assert.equal(page.buttons().length, 2);
  page.search('серова 8г');
  assert.equal(page.buttons().length, 1);
  assert.equal(page.buttons()[0].textContent, 'улица Серова, 8Г');
  page.search('4-я путевая 4');
  assert.equal(page.buttons().length, 2);
  page.search('4-я путевая 4я');
  assert.equal(page.buttons().length, 1);
  assert.equal(page.buttons()[0].textContent, '4-я Путевая улица, 4Я');
});

test('Находит букву в номере корпуса', async () => {
  const page = browser([building('Индустриальная улица, 11 к2А')]);
  await page.load();
  page.search('Индустриальная 11к2а');
  assert.equal(page.buttons().length, 1);
  assert.equal(page.buttons()[0].textContent, 'Индустриальная улица, 11 к2А');
});

test('Находит полный адрес с нестандартным обозначением литера', async () => {
  const page = browser([building('улица 70 лет Октября, 25 литЛ'), building('Партизанская улица, 5А лит С')]);
  await page.load();
  for (const address of ['улица 70 лет Октября, 25 литЛ', 'Партизанская улица, 5А лит С']) {
    page.search(address);
    assert.equal(page.buttons().length, 1);
    assert.equal(page.buttons()[0].textContent, address);
  }
});

test('Enter после быстрого изменения запроса выбирает новый адрес', async () => {
  const page = browser([building('улица Серова, 8'), building('улица Серова, 10')]);
  await page.load();
  page.search('серова 8');
  page.context.setTimeout = () => 1;
  page.search('серова 10');
  page.context.$('map-search').events.keydown({ key: 'Enter', preventDefault() {} });
  assert.equal(page.context.lastPopup.box.children[0].textContent, 'улица Серова, 10');
});

test('Показывает готовность городского справочника до ввода запроса', async () => {
  const page = browser([building('улица Серова, 8'), building('улица Серова, 10')]);
  await page.load();
  assert.match(page.context.$('map-catalog').textContent, /Адресов города: 2/);
  const missing = browser([], [], async () => ({ ok: false, status: 404 }));
  await missing.load();
  assert.match(missing.context.$('map-catalog').textContent, /недоступен/);
});

function houseListPage(response) {
  const page = browser([], [], response);
  const elementById = page.context.$;
  const createElement = page.context.document.createElement;
  page.context.document.createElement = tag => Object.assign(createElement(tag), { style: {} });
  Object.assign(page.context.document, {
    getElementById: elementById,
    documentElement: { style: { setProperty() {} } },
    querySelector: () => ({ offsetHeight: 48 })
  });
  page.context.window = { scrollY: 0, scrollTo: (_, y) => { page.context.window.scrollY = y; },
    closeMap: () => { page.context.closedMap = true; } };
  page.context.sessionStorage = { getItem: () => null, removeItem() {} };
  page.context.location = { hash: '', search: '' };
  const html = fs.readFileSync(path.join(__dirname, '../src/Avers.Server/wwwroot/m/index.html'), 'utf8');
  vm.runInContext(html.match(/<script>([\s\S]*?)<\/script>/)[1], page.context);
  page.html = html;
  page.houseButtons = () => elementById('houses').children.flatMap(li => li.children);
  page.filter = text => { elementById('house-filter').value = text; elementById('house-filter').oninput(); };
  return page;
}

test('Сохранённый город ищет адрес без входа и запросов служебных данных', async () => {
  let requests = 0;
  const page = houseListPage(() => { requests++; throw Error('Нет сети'); });
  const buildings = new Blob([JSON.stringify({ type: 'FeatureCollection', features: [building('улица Мира, 7')] })]);
  Object.assign(page.context, { Response, navigator: {}, cityPackage: async () => ({ buildings, savedAt: 1 }) });
  await vm.runInContext('openMap(null, true)', page.context);
  await page.load();
  page.search('Мира 7');
  assert.equal(page.buttons().length, 1);
  assert.equal(requests, 0);
  assert.equal(page.context.$('houses-open').hidden, true);
  assert.equal(page.context.$('map-save').hidden, true);
  assert.match(page.context.$('map-catalog').textContent, /на устройстве/);
});

test('Кэш оболочки содержит все шрифты и скрипты, не перехватывает API и операции записи', async () => {
  const dir = path.join(__dirname, '../src/Avers.Server/wwwroot/m');
  const events = {}, scope = 'https://example.test/m/';
  const context = vm.createContext({ URL, Request, self: { registration: { scope },
    addEventListener(name, handler) { events[name] = handler; } } });
  vm.runInContext(fs.readFileSync(path.join(dir, 'sw.js'), 'utf8'), context);
  const paths = vm.runInContext('[...files]', context).map(url => new URL(url).pathname);
  for (const file of paths) {
    assert.ok(file.startsWith('/m/'));
    assert.ok(fs.existsSync(path.join(dir, file.slice(3) || 'index.html')), file);
  }
  for (const file of fs.readdirSync(path.join(dir, 'map/fonts'), { recursive: true }).filter(x => x.endsWith('.pbf')))
    assert.ok(paths.includes('/m/map/fonts/' + file.replaceAll('\\', '/')));
  for (const [url, method] of [['/api/mobile/map/houses', 'GET'], ['/api/mobile/map/tiles', 'GET'],
    ['/api/auth/login', 'POST'], ['/m/', 'POST'], ['/m/private', 'GET'], ['https://other.test/m/', 'GET']])
    events.fetch({ request: new Request(new URL(url, scope), { method }), respondWith() { assert.fail(url); } });
});

test('Поздний ответ карточки не смешивает сведения двух домов', async () => {
  const replies = [];
  const page = houseListPage(() => new Promise(resolve => replies.push(resolve)));
  const first = vm.runInContext('openHouse(1)', page.context);
  const second = vm.runInContext('openHouse(2)', page.context);
  replies[1]({ ok: true, json: async () => ({ address: 'Дом 2', schemes: [] }) });
  await second;
  replies[0]({ ok: true, json: async () => ({ address: 'Дом 1', schemes: [] }) });
  await first;
  assert.deepEqual(page.context.$('house-body').children.filter(e => e.tagName === 'h1').map(e => e.textContent), ['Дом 2']);
});

test('Выход во время загрузки схемы не открывает её поверх входа', async () => {
  let complete;
  const page = houseListPage(() => new Promise(resolve => { complete = resolve; }));
  page.context.createImageBitmap = async () => ({ width: 1, height: 1, close() {} });
  page.context.$('viewer-canvas').getContext = () => ({ drawImage() {}, clearRect() {} });
  page.context.alert = () => {};
  const loading = vm.runInContext('token = "audit"; openScheme(1, document.createElement("button"))', page.context);
  vm.runInContext('logout()', page.context);
  complete({ ok: true, blob: async () => ({}) });
  await loading;
  assert.equal(page.context.$('login').hidden, false);
  assert.equal(page.context.$('viewer').hidden, true);
});

test('Поздний ответ первого входа не заменяет второй сеанс', async () => {
  const replies = [];
  const page = houseListPage(() => new Promise(resolve => replies.push(resolve)));
  page.context.sessionStorage.setItem = () => {};
  const first = vm.runInContext('$("login").onsubmit({ preventDefault() {} })', page.context);
  const second = vm.runInContext('$("login").onsubmit({ preventDefault() {} })', page.context);
  replies[1]({ ok: true, json: async () => ({ accessToken: 'second-session' }) });
  await second;
  replies[0]({ ok: true, json: async () => ({ accessToken: 'first-session' }) });
  await first;
  assert.equal(vm.runInContext('token', page.context), 'second-session');
});

test('Сбой сети при входе показывает сообщение и позволяет повторить вход', async () => {
  const page = houseListPage(async () => { throw new Error('offline'); });
  await vm.runInContext('$("login").onsubmit({ preventDefault() {} })', page.context);
  assert.match(page.context.$('login-error').textContent, /связи с сервером/);
  assert.equal(vm.runInContext('token', page.context), null);
});

const ownHouses = [
  { id: 1, address: 'ул. Волочаевская, д. 19' },
  { id: 2, address: 'ул. Волочаевская, д. 19Д' },
  { id: 3, address: 'ул. Братская, д. 18' }
];
const houseResponse = houses => async path => {
  const url = new URL(path, 'http://avers.test');
  const terms = (url.searchParams.get('q') || '').toLowerCase().split(/\s+/).filter(Boolean);
  const matches = houses.filter(h => terms.every(word => h.address.toLowerCase().includes(word)));
  const offset = Number(url.searchParams.get('offset')) || 0;
  return { ok: true, json: async () => ({ houses: matches.slice(offset, offset + 50), total: matches.length }) };
};
const settled = () => new Promise(resolve => setImmediate(resolve));

test('Дома Аверса сразу открывает список, без верхней кнопки Поиск', async () => {
  const page = houseListPage(houseResponse(ownHouses));
  vm.runInContext('show("map")', page.context);
  await page.context.$('houses-open').onclick();
  assert.equal(page.context.$('map').hidden, true);
  assert.equal(page.context.$('search').hidden, false);
  assert.equal(page.houseButtons().length, 3);
  assert.doesNotMatch(page.html, /id="list-open"/);
  assert.match(page.html, /id="houses-open"[^>]*>Дома Аверса</);
});

test('Поиск над списком фильтрует дома Аверса; очистка возвращает список', async () => {
  const page = houseListPage(houseResponse(ownHouses));
  await page.context.$('houses-open').onclick();
  page.filter('ВОЛОЧ 19');
  await settled();
  assert.equal(page.houseButtons().length, 2);
  page.filter('братская');
  await settled();
  assert.equal(page.houseButtons()[0].textContent, 'ул. Братская, д. 18');
  page.filter('');
  await settled();
  assert.equal(page.houseButtons().length, 3);
});

test('Реестр из 15000 домов выдаёт адреса страницами, включая конец всей базы', async () => {
  const page = houseListPage(houseResponse(Array.from({ length: 15000 }, (_, id) => ({ id, address: `ул. Тестовая, д. ${id + 1}` }))));
  await page.context.$('houses-open').onclick();
  assert.equal(page.houseButtons().length, 50);
  assert.match(page.context.$('search-note').textContent, /50 из 15000/);
  await page.context.$('houses-more').onclick();
  assert.equal(page.houseButtons().length, 100);
  page.filter('15000');
  await settled();
  assert.deepEqual(page.houseButtons().map(b => b.textContent), ['ул. Тестовая, д. 15000']);
});

test('Возврат из дома восстанавливает фильтр, строки и прокрутку без запроса', async () => {
  let listRequests = 0;
  const page = houseListPage(async path => {
    if (path.includes('/house-directory')) { listRequests++; return houseResponse(ownHouses)(path); }
    return { ok: true, json: async () => path.endsWith('/tickets') ? { total: 0, items: [] } : { address: 'Дом', schemes: [] } };
  });
  await page.context.$('houses-open').onclick();
  page.filter('волоч');
  await settled();
  const rows = page.houseButtons(), requests = listRequests;
  page.context.window.scrollY = 480;
  await rows[1].onclick();
  await page.context.$('back').onclick();
  assert.equal(listRequests, requests);
  assert.equal(page.houseButtons()[1], rows[1]);
  assert.equal(page.context.$('house-filter').value, 'волоч');
  assert.equal(page.context.window.scrollY, 480);
});

test('Ответ 503 при входе отличим от неверного пароля и ограничения попыток', async () => {
  for (const [status, message] of [[503, /сервер временно недоступен/i], [401, /неверный логин или пароль/i], [429, /много попыток/i]]) {
    const page = houseListPage(async () => ({ ok: false, status }));
    await vm.runInContext('$("login").onsubmit({ preventDefault() {} })', page.context);
    assert.match(page.context.$('login-error').textContent, message);
  }
});

test('Запрос, введённый во время загрузки домов, применяется к полученному списку', async () => {
  const replies = [];
  const page = houseListPage(() => new Promise(resolve => replies.push(resolve)));
  const loading = page.context.$('houses-open').onclick();
  page.filter('братская');
  assert.match(page.context.$('search-note').textContent, /Загружаем/);
  replies[1]({ ok: true, json: async () => ({ houses: ownHouses.slice(2), total: 1 }) });
  await settled();
  replies[0]({ ok: true, json: async () => ({ houses: ownHouses, total: ownHouses.length }) });
  await loading;
  assert.equal(page.houseButtons().length, 1);
  assert.equal(page.houseButtons()[0].textContent, ownHouses[2].address);
});

test('Выход во время загрузки не показывает дома прошлого сеанса', async () => {
  let complete;
  const page = houseListPage(() => new Promise(resolve => { complete = resolve; }));
  const loading = page.context.$('houses-open').onclick();
  vm.runInContext('logout()', page.context);
  complete({ ok: true, json: async () => ({ houses: ownHouses }) });
  await loading;
  assert.equal(page.context.$('login').hidden, false);
  assert.equal(page.houseButtons().length, 0);
});

test('Сбой загрузки домов показан явно и не маскируется поиском', async () => {
  const page = houseListPage(async () => ({ ok: false, status: 503 }));
  await page.context.$('houses-open').onclick();
  page.filter('братская');
  await settled();
  assert.match(page.context.$('search-note').textContent, /Ошибка сервера: 503/);
});

test('Телефон показывает квартиру, неисправность и ответственного открытой заявки дома', async () => {
  const page = houseListPage(async () => ({ ok: true, json: async () => ({ total: 201, items: [{
    number: 12, reference: 'АДС № 12', date: '2026-11-26', section: '2', apartment: '68', kindTitle: 'Антенна',
    fault: '<img src=x onerror=alert(1)> Нет сигнала', responsible: 'Не назначен', statusTitle: 'Принята', dueDate: '2026-11-29', dueText: 'До 29.11.2026'
  }] }) }));
  page.context.ticketTarget = page.context.document.createElement('section');
  await vm.runInContext('loadHouseTickets(1, ticketTarget, viewRequest)', page.context);
  const textOf = element => [element.textContent, ...element.children.map(textOf)].join(' ');
  const result = textOf(page.context.ticketTarget);
  assert.match(result, /Квартира 68/);
  assert.match(result, /Ответственный Не назначен/);
  assert.match(result, /Принята/);
  assert.match(result, /Показаны последние 1 из 201/);
  assert.match(result, /<img src=x onerror=alert\(1\)> Нет сигнала/);
  assert.equal(page.context.ticketTarget.children.some(element => element.tagName === 'img'), false);
});

test('Поздний ответ заявок не наполняет карточку после ухода из дома', async () => {
  let complete;
  const page = houseListPage(() => new Promise(resolve => { complete = resolve; }));
  page.context.ticketTarget = page.context.document.createElement('section');
  const loading = vm.runInContext('loadHouseTickets(1, ticketTarget, viewRequest)', page.context);
  vm.runInContext('show("search")', page.context);
  complete({ ok: true, json: async () => ({ total: 0, items: [] }) });
  await loading;
  assert.equal(page.context.ticketTarget.children.length, 0);
});

test('Домофонные заявки имеют отдельный номер и не получают вымышленный срок', async () => {
  const page = houseListPage(async () => ({ ok: true, json: async () => ({ total: 1, items: [{
    number: 12, reference: 'Домофон № 12', source: 'Intercom', date: '2026-11-26', section: '2', apartment: '',
    kindTitle: 'Домофон · техническая заявка', fault: 'Не открывается дверь', responsible: 'Петров',
    statusTitle: 'Принята', dueDate: null, dueText: 'Срок не указан'
  }] }) }));
  page.context.ticketTarget = page.context.document.createElement('section');
  await vm.runInContext('loadHouseTickets(1, ticketTarget, viewRequest)', page.context);
  const textOf = element => [element.textContent, ...element.children.map(textOf)].join(' ');
  const result = textOf(page.context.ticketTarget);
  assert.match(result, /Домофон № 12/);
  assert.match(result, /Срок не указан/);
  assert.doesNotMatch(result, /1970|undefined/);
});
