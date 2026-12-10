import fs from 'node:fs';

const file = process.argv[2];
if (!file) throw new Error('Usage: node dxf-inspect.mjs <file.dxf>');
const lines = fs.readFileSync(file, 'latin1').split(/\r?\n/);
const pairs = [];
for (let i = 0; i + 1 < lines.length; i += 2) {
  pairs.push([lines[i].trim(), lines[i + 1]]);
}

let section = '';
let entity = null;
const counts = new Map();
const samples = new Map();
const faces = [];
const values = [];
const elementIds = [];
const group = (groups, code) => groups.find(([c]) => c === String(code))?.[1];
const flush = () => {
  if (!entity) return;
  const layer = entity.groups.find(([code]) => code === '8')?.[1] ?? '0';
  const key = `${layer} / ${entity.type}`;
  counts.set(key, (counts.get(key) ?? 0) + 1);
  if (!samples.has(key)) samples.set(key, entity.groups);
  if (key === 'layer_elements / 3DFACE') {
    const vertices = [0, 1, 2, 3].map(i => [
      Number(group(entity.groups, 10 + i)),
      Number(group(entity.groups, 20 + i)),
      Number(group(entity.groups, 30 + i))
    ]);
    const unique = vertices.filter((vertex, i) =>
      vertices.findIndex(other => other.every((value, j) => value === vertex[j])) === i);
    faces.push({
      vertices: unique,
      color: Number(group(entity.groups, 420)),
      center: [0, 1, 2].map(j =>
        unique.reduce((sum, vertex) => sum + vertex[j], 0) / unique.length)
    });
  }
  if (key === 'layer_result_values / TEXT' || key === 'layer_elements_ids / TEXT') {
    const item = {
      text: group(entity.groups, 1)?.trim(),
      point: [10, 20, 30].map(code => Number(group(entity.groups, code))),
      align: [11, 21, 31].map(code => Number(group(entity.groups, code))),
      height: Number(group(entity.groups, 40)),
      angle: Number(group(entity.groups, 50))
    };
    (key.startsWith('layer_result') ? values : elementIds).push(item);
  }
};

for (let i = 0; i < pairs.length; i++) {
  const [code, value] = pairs[i];
  if (code === '0' && value === 'SECTION') {
    flush(); entity = null;
    section = pairs[i + 1]?.[1] ?? '';
    i++;
    continue;
  }
  if (code === '0' && value === 'ENDSEC') {
    flush(); entity = null; section = '';
    continue;
  }
  if (section !== 'ENTITIES') continue;
  if (code === '0') {
    flush();
    entity = { type: value, groups: [] };
  } else if (entity) {
    entity.groups.push([code, value]);
  }
}
flush();

console.log(`Pairs: ${pairs.length}; entity classes:`);
for (const [key, count] of [...counts].sort((a, b) => b[1] - a[1])) {
  console.log(`${key}: ${count}`);
}
for (const key of [...samples.keys()].filter(key => /layer_elements|layer_result_values/.test(key))) {
  console.log(`\nSample ${key}:`);
  console.log(samples.get(key).slice(0, 45).map(([code, value]) => `${code}=${value}`).join(' | '));
}

if (faces.length === values.length && faces.length === elementIds.length) {
  const offsets = faces.map((face, i) => values[i].point.map((coordinate, j) => coordinate - face.center[j]));
  const idOffsets = faces.map((face, i) => elementIds[i].point.map((coordinate, j) => coordinate - face.center[j]));
  const stats = data => [0, 1, 2].map(j => {
    const sorted = data.map(item => item[j]).sort((a, b) => a - b);
    return { min: sorted[0], median: sorted[Math.floor(sorted.length / 2)], max: sorted.at(-1) };
  });
  console.log('\nBy-index result-text offset (x/y/z):', JSON.stringify(stats(offsets)));
  console.log('By-index element-ID offset (x/y/z):', JSON.stringify(stats(idOffsets)));
  console.log('Numeric labels:', values.filter(item => Number.isFinite(Number(item.text))).length);
  const centerKeys = new Set(faces.map(face => face.center.slice(0, 2).map(v => v.toFixed(6)).join(',')));
  console.log('Unique XY centers:', centerKeys.size);
  const labelHeights = new Set(values.map(item => item.height));
  console.log('Text heights:', [...labelHeights]);
  const invalidOffsets = offsets.filter((offset, i) =>
    Math.abs(offset[0] - values[i].height) > 0.001 ||
    Math.abs(offset[1] - values[i].height) > 0.001 ||
    Math.abs(offset[2]) > 0.001).length;
  console.log('Offset != text height (tolerance 0.001):', invalidOffsets);
  const bounds = [0, 1, 2].map(j => {
    const coordinates = faces.flatMap(face => face.vertices.map(v => v[j]));
    return [Math.min(...coordinates), Math.max(...coordinates)];
  });
  console.log('Face XYZ bounds:', JSON.stringify(bounds));
  const numeric = values.map(item => Number(item.text));
  console.log('Result range:', Math.min(...numeric), Math.max(...numeric));
  const byCenter = new Map(faces.map((face, i) =>
    [face.center.slice(0, 2).map(v => v.toFixed(4)).join(','), i]));
  let adjacentDifferent = null;
  for (let i = 0; i < faces.length && !adjacentDifferent; i++) {
    const [x, y] = faces[i].center;
    for (const [dx, dy] of [[0.3, 0], [0, 0.3]]) {
      const j = byCenter.get([(x + dx).toFixed(4), (y + dy).toFixed(4)].join(','));
      if (j !== undefined && faces[i].color === faces[j].color && values[i].text !== values[j].text) {
        adjacentDifferent = { first: { elementId: elementIds[i].text, value: values[i].text, center: faces[i].center },
          second: { elementId: elementIds[j].text, value: values[j].text, center: faces[j].center }, color: faces[i].color };
        break;
      }
    }
  }
  console.log('Adjacent same-color different-value example:', JSON.stringify(adjacentDifferent));
  console.log('First five face/value/ID triples:');
  for (let i = 0; i < 5; i++) {
    console.log(JSON.stringify({ center: faces[i].center, result: values[i], elementId: elementIds[i] }));
  }

  const key = (x, y) => `${Math.round(x * 100)},${Math.round(y * 100)}`;
  const buckets = new Map();
  faces.forEach((face, i) => {
    const bucket = key(face.center[0], face.center[1]);
    if (!buckets.has(bucket)) buckets.set(bucket, []);
    buckets.get(bucket).push(i);
  });
  const paired = new Array(faces.length);
  let unmatched = 0;
  let ambiguous = 0;
  for (const value of values) {
    const x = value.point[0] - value.height;
    const y = value.point[1] - value.height;
    const bx = Math.round(x * 100);
    const by = Math.round(y * 100);
    const candidates = [];
    for (let dx = -1; dx <= 1; dx++) for (let dy = -1; dy <= 1; dy++) {
      for (const i of buckets.get(`${bx + dx},${by + dy}`) ?? []) {
        if (Math.hypot(faces[i].center[0] - x, faces[i].center[1] - y) < 0.001) {
          candidates.push(i);
        }
      }
    }
    if (candidates.length === 0) unmatched++;
    else if (candidates.length > 1 || paired[candidates[0]]) ambiguous++;
    else paired[candidates[0]] = value.text;
  }
  console.log('Spatial pairing:', JSON.stringify({ paired: paired.filter(Boolean).length, unmatched, ambiguous }));

  const isOnSegment = (p, a, b, tolerance = 1e-8) => {
    const cross = (p[0] - a[0]) * (b[1] - a[1]) - (p[1] - a[1]) * (b[0] - a[0]);
    return Math.abs(cross) <= tolerance &&
      p[0] >= Math.min(a[0], b[0]) - tolerance && p[0] <= Math.max(a[0], b[0]) + tolerance &&
      p[1] >= Math.min(a[1], b[1]) - tolerance && p[1] <= Math.max(a[1], b[1]) + tolerance;
  };
  const contains = (polygon, point) => {
    let inside = false;
    let boundary = false;
    for (let j = 0, k = polygon.length - 1; j < polygon.length; k = j++) {
      const a = polygon[k];
      const b = polygon[j];
      if (isOnSegment(point, a, b)) boundary = true;
      if ((a[1] > point[1]) !== (b[1] > point[1]) &&
          point[0] < (b[0] - a[0]) * (point[1] - a[1]) / (b[1] - a[1]) + a[0]) inside = !inside;
    }
    return { inside: inside || boundary, boundary };
  };
  if (process.argv.length >= 5) {
    const point = [Number(process.argv[3]), Number(process.argv[4])];
    if (point.some(number => !Number.isFinite(number))) throw new Error('X and Y must be numbers');
    const hits = [];
    faces.forEach((face, i) => {
      const hit = contains(face.vertices, point);
      if (hit.inside) hits.push({ elementId: elementIds[i].text, value: paired[i], boundary: hit.boundary });
    });
    console.log('Lookup:', JSON.stringify({ point, status: hits.length === 1 && !hits[0].boundary ? 'unique' : hits.length === 0 ? 'outside' : 'ambiguous', hits }));
  }
}
