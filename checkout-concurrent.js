import http from 'k6/http';
import exec from 'k6/execution';

export function setup() {
  const headers = { Authorization: `Bearer ${__ENV.CHECKOUT_TOKEN}` };
  const quoteIds = [];

  for (let i = 0; i < 4; i++) {
    const response = http.post(
      'http://localhost:5090/checkout/quotes',
      null,
      { headers },
    );

    if (response.status !== 200) {
      throw new Error(`Quote ${i + 1} creation failed with HTTP ${response.status}`);
    }

    quoteIds.push(response.json('id'));
  }

  return quoteIds;
}

export const options = {
  scenarios: {
    checkout: { executor: 'per-vu-iterations', vus: 4, iterations: 1 },
  },
};

export default function (quoteIds) {
  const quoteId = quoteIds[exec.vu.idInTest - 1];
  const response = http.post(
    `http://localhost:5090/checkout/quotes/${quoteId}/confirm`,
    null,
    { headers: { Authorization: `Bearer ${__ENV.CHECKOUT_TOKEN}` } },
  );

  console.log(`${quoteId} HTTP ${response.status} ${response.timings.duration} ms ${response.body}`);
}