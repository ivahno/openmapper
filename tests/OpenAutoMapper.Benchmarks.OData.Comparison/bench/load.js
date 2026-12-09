// k6 load for compare.py: VUS keep-alive connections, each sending GET URL (X-Tenant: 1) back to back for DUR.
// The summary (request rate, latency percentiles, non-2xx rate) goes to OUT as JSON.
import http from 'k6/http';

export const options = {
  vus: Number(__ENV.VUS),
  duration: __ENV.DUR,
  discardResponseBodies: true,
  summaryTrendStats: ['med', 'p(95)', 'p(99)', 'avg', 'max'],
};

const params = { headers: { 'X-Tenant': '1' } };

export default function () {
  http.get(__ENV.URL, params);
}

export function handleSummary(data) {
  return { [__ENV.OUT]: JSON.stringify(data) };
}
