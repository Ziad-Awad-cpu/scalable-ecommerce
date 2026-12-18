import http from 'k6/http';

export const options = {
  scenarios: {
    catalog: {
      executor: 'constant-arrival-rate',
      rate: Number(__ENV.RATE ?? 5),
      timeUnit: '1s',
      duration: '20s',
      preAllocatedVUs: 10,
    },
  },
};

export default function () {
  http.get('http://localhost:5090/products');
}