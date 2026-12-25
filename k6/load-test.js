// Spuštění (zapíše potvrzené zápisy jako NDJSON do confirmed-writes.ndjson,
// souhrn běhu zvlášť do summary.txt, a kompletní časovou řadu všech požadavků
// - i neúspěšných - do raw-metrics.json přes vestavěný k6 výstup; z toho se počítá
// Downtime a podíl neúspěšných požadavků, viz tools/MetricsCompute). Tokeny
// tenantů se berou z k6/.env (viz k6/.env.example) - do gitu se necommitují:
//
//   set -a; source k6/.env; set +a
//   docker run --rm -v <cesta k této složce>:/scripts \
//     -e BASE_URL=http://host.docker.internal:5100 \
//     -e TENANT1_TOKEN -e TENANT2_TOKEN -e TENANT3_TOKEN \
//     --add-host=host.docker.internal:host-gateway \
//     grafana/k6 run --log-format raw --quiet --out json=/scripts/raw-metrics.json /scripts/load-test.js \
//     2> confirmed-writes.ndjson 1> summary.txt
import http from 'k6/http';
import { check, sleep } from 'k6';
import exec from 'k6/execution';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5100';
const TIMEOUT = '2s';

// Intenzita stanovena pilotním ověřením (2026-12-23): při ARRIVAL_RATE=5/tenant na
// realistickém rozpočtu CPU (viz k8s/*.yaml resources) selhávalo až 5 % požadavků
// (Orders 19 %) - přetížení, ne skutečná chyba. Při 2/tenant čisté 0 % s rezervou.
const ARRIVAL_RATE = Number(__ENV.ARRIVAL_RATE || 2);
const PRE_ALLOCATED_VUS = Number(__ENV.PRE_ALLOCATED_VUS || 10);
const MAX_VUS = Number(__ENV.MAX_VUS || 20);
const DURATION = __ENV.DURATION || '2m';

const ORDER_TARGET_POOL_SIZE = Number(__ENV.ORDER_TARGET_POOL_SIZE || MAX_VUS);
const UPDATE_SLOT_POOL_SIZE = Number(__ENV.UPDATE_SLOT_POOL_SIZE || MAX_VUS);

const OP_WEIGHTS = { list: 0.5, order: 0.25, writeProduct: 0.25 };
const WRITE_CREATE_VS_UPDATE = 0.5;

const TENANTS = [
  { id: '11111111-1111-1111-1111-111111111111', token: __ENV.TENANT1_TOKEN },
  { id: '22222222-2222-2222-2222-222222222222', token: __ENV.TENANT2_TOKEN },
  { id: '33333333-3333-3333-3333-333333333333', token: __ENV.TENANT3_TOKEN },
];

export const options = {
  scenarios: Object.fromEntries(
    TENANTS.map((tenant, index) => [
      `tenant_${index}`,
      {
        executor: 'constant-arrival-rate',
        rate: ARRIVAL_RATE,
        timeUnit: '1s',
        duration: DURATION,
        preAllocatedVUs: PRE_ALLOCATED_VUS,
        maxVUs: MAX_VUS,
        exec: 'run',
        env: { TENANT_INDEX: String(index) },
        tags: { tenant: tenant.id },
      },
    ])
  ),
};

function authHeaders(token) {
  return { 'Content-Type': 'application/json', Authorization: `Bearer ${token}` };
}

// Muj navrh: prvni pozadavek z cerstveho k6 kontejneru na host.docker.internal obcas
// neprojde (studeny start site), i kdyz backend bezi v poradku - tenhle retry je jen
// v setup() (pred merenym oknem), takze nema vliv na merene metriky.
function postWithRetry(url, body, headers, maxAttempts = 20) {
  for (let attempt = 1; attempt <= maxAttempts; attempt++) {
    const res = http.post(url, body, { headers, timeout: TIMEOUT });
    if (res.body !== null) return res;
    if (attempt < maxAttempts) sleep(1);
  }
  throw new Error(`setup: opakovane selhani POST ${url} po ${maxAttempts} pokusech`);
}

function randomPrice() {
  return Math.round((Math.random() * 490 + 10) * 100) / 100;
}

function pickOperation() {
  const r = Math.random();
  let acc = 0;
  for (const [op, weight] of Object.entries(OP_WEIGHTS)) {
    acc += weight;
    if (r < acc) return op;
  }
  return 'list';
}

// Vytvoří pevné pooly testovacích dat pro každého tenanta před zahájením zátěže:
// - orderTargets: produkty, jejichž cena se po celou dobu běhu neměnní (objednávají se)
// - updateSlots: produkty, jejichž cena se v průběhu běhu opakovaně mění
export function setup() {
  const pools = TENANTS.map((tenant) => {
    const headers = authHeaders(tenant.token);

    const orderTargets = [];
    for (let i = 0; i < ORDER_TARGET_POOL_SIZE; i++) {
      const price = randomPrice();
      const res = postWithRetry(
        `${BASE_URL}/catalog-api/products`,
        JSON.stringify({ name: `order-target-${i}`, price }),
        headers
      );
      const id = res.json('id');
      orderTargets.push({ id, price });
      console.log(JSON.stringify({ type: 'product', tenantId: tenant.id, productId: id, price, timestamp: Date.now() }));
    }

    const updateSlots = [];
    for (let i = 0; i < UPDATE_SLOT_POOL_SIZE; i++) {
      const price = randomPrice();
      const res = postWithRetry(
        `${BASE_URL}/catalog-api/products`,
        JSON.stringify({ name: `update-slot-${i}`, price }),
        headers
      );
      const id = res.json('id');
      updateSlots.push(id);
      console.log(JSON.stringify({ type: 'product', tenantId: tenant.id, productId: id, price, timestamp: Date.now() }));
    }

    return { orderTargets, updateSlots };
  });

  return { pools };
}

export function run(data) {
  const tenantIndex = Number(__ENV.TENANT_INDEX);
  const tenant = TENANTS[tenantIndex];
  const pool = data.pools[tenantIndex];
  const headers = authHeaders(tenant.token);
  const baseTags = { tenant: tenant.id };

  const op = pickOperation();

  if (op === 'list') {
    const res = http.get(`${BASE_URL}/catalog-api/products`, {
      headers,
      timeout: TIMEOUT,
      tags: { ...baseTags, op: 'list' },
    });
    check(res, { 'list 2xx': (r) => r.status >= 200 && r.status < 300 });
    return;
  }

  if (op === 'order') {
    const target = pool.orderTargets[exec.scenario.iterationInTest % pool.orderTargets.length];
    const res = http.post(`${BASE_URL}/orders-api/orders`, JSON.stringify({ productId: target.id }), {
      headers,
      timeout: TIMEOUT,
      tags: { ...baseTags, op: 'order' },
    });
    check(res, { 'order 2xx': (r) => r.status >= 200 && r.status < 300 });
    if (res.status >= 200 && res.status < 300) {
      console.log(
        JSON.stringify({
          type: 'order',
          tenantId: tenant.id,
          orderId: res.json('id'),
          productId: target.id,
          expectedPrice: target.price,
          timestamp: Date.now(),
        })
      );
    }
    return;
  }

  // op === 'writeProduct': vytvoření nového produktu, nebo úprava ceny existujícího ze "slotu".
  // Sloty jsou rozdělené mezi iterace tak, že na jeden slot nesahají dvě soubežně běžící
  // iterace - viz výpočet slotIndex níže (iterationInTest je per-scénářový čítač bez souběhu).
  if (Math.random() < WRITE_CREATE_VS_UPDATE) {
    const price = randomPrice();
    const name = `load-created-${exec.scenario.iterationInTest}`;
    const res = http.post(`${BASE_URL}/catalog-api/products`, JSON.stringify({ name, price }), {
      headers,
      timeout: TIMEOUT,
      tags: { ...baseTags, op: 'create-product' },
    });
    check(res, { 'create 2xx': (r) => r.status >= 200 && r.status < 300 });
    if (res.status >= 200 && res.status < 300) {
      console.log(
        JSON.stringify({ type: 'product', tenantId: tenant.id, productId: res.json('id'), price, timestamp: Date.now() })
      );
    }
  } else {
    const slotIndex = exec.scenario.iterationInTest % pool.updateSlots.length;
    const productId = pool.updateSlots[slotIndex];
    const price = randomPrice();
    const res = http.put(`${BASE_URL}/catalog-api/products/${productId}/price`, JSON.stringify({ price }), {
      headers,
      timeout: TIMEOUT,
      tags: { ...baseTags, op: 'update-product' },
    });
    check(res, { 'update 2xx': (r) => r.status >= 200 && r.status < 300 });
    if (res.status >= 200 && res.status < 300) {
      console.log(
        JSON.stringify({ type: 'product', tenantId: tenant.id, productId, price, timestamp: Date.now() })
      );
    }
  }
}
