// Spuštění (zapíše potvrzené zápisy jako NDJSON do confirmed-writes.ndjson,
// souhrn běhu zvlášť do summary.txt):
//
//   docker run --rm -v <cesta k této složce>:/scripts \
//     -e BASE_URL=http://host.docker.internal:5100 \
//     --add-host=host.docker.internal:host-gateway \
//     grafana/k6 run --log-format raw --quiet /scripts/load-test.js \
//     2> confirmed-writes.ndjson 1> summary.txt
import http from 'k6/http';
import { check } from 'k6';
import exec from 'k6/execution';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5100';
const TIMEOUT = '2s';

// TODO: intenzitu a poměr operací stanoví pilotní ověření - zatím orientační výchozí hodnoty.
const ARRIVAL_RATE = Number(__ENV.ARRIVAL_RATE || 5);
const PRE_ALLOCATED_VUS = Number(__ENV.PRE_ALLOCATED_VUS || 10);
const MAX_VUS = Number(__ENV.MAX_VUS || 20);
const DURATION = __ENV.DURATION || '2m';

const ORDER_TARGET_POOL_SIZE = Number(__ENV.ORDER_TARGET_POOL_SIZE || MAX_VUS);
const UPDATE_SLOT_POOL_SIZE = Number(__ENV.UPDATE_SLOT_POOL_SIZE || MAX_VUS);

const OP_WEIGHTS = { list: 0.5, order: 0.25, writeProduct: 0.25 };
const WRITE_CREATE_VS_UPDATE = 0.5;

const TENANTS = [
  {
    id: '11111111-1111-1111-1111-111111111111',
    token:
      'eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ0ZW5hbnRfaWQiOiIxMTExMTExMS0xMTExLTExMTEtMTExMS0xMTExMTExMTExMTEiLCJuYmYiOjE3OTc2OTg0NDAsImV4cCI6MTk1NTQ2NDg0MCwiaWF0IjoxNzk3Njk4NDQwfQ.T-aKjLpZlYdPg0sYLyyvDMErM96k9Ab9yQZvtjycGyM',
  },
  {
    id: '22222222-2222-2222-2222-222222222222',
    token:
      'eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ0ZW5hbnRfaWQiOiIyMjIyMjIyMi0yMjIyLTIyMjItMjIyMi0yMjIyMjIyMjIyMjIiLCJuYmYiOjE3OTc2OTg0NDEsImV4cCI6MTk1NTQ2NDg0MSwiaWF0IjoxNzk3Njk4NDQxfQ.cTOTJ_u-4EEazE-z1r_oNdRYdgfOM260TGn6MmWQVGI',
  },
  {
    id: '33333333-3333-3333-3333-333333333333',
    token:
      'eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ0ZW5hbnRfaWQiOiIzMzMzMzMzMy0zMzMzLTMzMzMtMzMzMy0zMzMzMzMzMzMzMzMiLCJuYmYiOjE3OTc2OTg0NDEsImV4cCI6MTk1NTQ2NDg0MSwiaWF0IjoxNzk3Njk4NDQxfQ.nDADjjRz0rJGEMnkNpLrXynttrCVzneldDobM-tWfZI',
  },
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
      const res = http.post(
        `${BASE_URL}/catalog-api/products`,
        JSON.stringify({ name: `order-target-${i}`, price }),
        { headers, timeout: TIMEOUT }
      );
      const id = res.json('id');
      orderTargets.push({ id, price });
      console.log(JSON.stringify({ type: 'product', tenantId: tenant.id, productId: id, price, timestamp: Date.now() }));
    }

    const updateSlots = [];
    for (let i = 0; i < UPDATE_SLOT_POOL_SIZE; i++) {
      const price = randomPrice();
      const res = http.post(
        `${BASE_URL}/catalog-api/products`,
        JSON.stringify({ name: `update-slot-${i}`, price }),
        { headers, timeout: TIMEOUT }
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
