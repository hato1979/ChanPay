const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function deferred() {
  let resolve, reject;
  const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
  return { promise, resolve, reject };
}

function makeStream() {
  const track = { stopped: false, stop() { this.stopped = true; } };
  return { track, getTracks: () => [track] };
}

function browser(getUserMedia, detect, options = {}) {
  const timers = new Map();
  const errors = [];
  let nextTimer = 1;
  const video = { srcObject: null, readyState: 2, videoWidth: 1280, videoHeight: 720, play: async () => {} };
  class BarcodeDetector { detect() { return detect(); } }
  const window = { ...(options.native === false ? {} : { BarcodeDetector }) };
  if (options.jsQR) window.jsQR = options.jsQR;
  const sandbox = {
    window, ...(options.native === false ? {} : { BarcodeDetector }), navigator: { mediaDevices: { getUserMedia } },
    document: { getElementById: () => video, createElement: () => ({ getContext: () => options.context === undefined ? {} : options.context }) },
    setInterval: callback => { const id = nextTimer++; timers.set(id, callback); return id; },
    clearInterval: id => timers.delete(id), console: { error: (...args) => errors.push(args) }
  };
  const script = fs.readFileSync(path.join(__dirname, '..', '..', 'src', 'ChanPay.Web', 'wwwroot', 'js', 'chanpay.js'), 'utf8');
  vm.runInNewContext(script, sandbox);
  return { api: window.chanpay, video, timers, errors, tick: () => [...timers.values()][0]() };
}

const reference = calls => ({ invokeMethodAsync: async (...args) => { calls.push(args); } });

test('stopping while camera permission is pending stops a late stream', async () => {
  const request = deferred();
  const stream = makeStream();
  const b = browser(() => request.promise, async () => []);
  const start = b.api.startQr('video', reference([]), 1);
  b.api.stopQr();
  request.resolve(stream);
  assert.match(await start, /中止/);
  assert.equal(stream.track.stopped, true);
  assert.equal(b.video.srcObject, null);
  assert.equal(b.timers.size, 0);
});

test('a late cancelled request does not stop a replacement camera', async () => {
  const request = deferred();
  const oldStream = makeStream();
  const newStream = makeStream();
  let requests = 0;
  const b = browser(() => ++requests === 1 ? request.promise : Promise.resolve(newStream), async () => []);
  const oldStart = b.api.startQr('video', reference([]), 1);
  assert.equal(await b.api.startQr('video', reference([]), 2), null);
  request.resolve(oldStream);
  assert.match(await oldStart, /中止/);
  assert.equal(oldStream.track.stopped, true);
  assert.equal(newStream.track.stopped, false);
  assert.equal(b.video.srcObject, newStream);
  assert.equal(b.timers.size, 1);
  b.api.stopQr();
});

test('stopping while video playback is starting releases the stream', async () => {
  const playback = deferred();
  const stream = makeStream();
  const b = browser(async () => stream, async () => []);
  b.video.play = () => playback.promise;
  const start = b.api.startQr('video', reference([]), 3);
  await Promise.resolve();
  b.api.stopQr();
  playback.resolve();
  assert.match(await start, /中止/);
  assert.equal(stream.track.stopped, true);
  assert.equal(b.video.srcObject, null);
  assert.equal(b.timers.size, 0);
});

test('only one detection runs and stopped detections cannot deliver a result', async () => {
  const detection = deferred();
  const stream = makeStream();
  const calls = [];
  let count = 0;
  const b = browser(async () => stream, () => { count++; return detection.promise; });
  assert.equal(await b.api.startQr('video', reference(calls), 4), null);
  const first = b.tick();
  await b.tick();
  assert.equal(count, 1);
  b.api.stopQr();
  detection.resolve([{ rawValue: 'stale' }]);
  await first;
  assert.equal(stream.track.stopped, true);
  assert.equal(b.video.srcObject, null);
  assert.equal(calls.length, 0);
});

test('successful detection stops the stream and emits a single result', async () => {
  const stream = makeStream();
  const calls = [];
  const b = browser(async () => stream, async () => [{ rawValue: 'qr-data' }]);
  assert.equal(await b.api.startQr('video', reference(calls), 7), null);
  await b.tick();
  assert.equal(stream.track.stopped, true);
  assert.equal(b.video.srcObject, null);
  assert.deepEqual(calls, [['OnQrScanned', 'qr-data', 7]]);
  assert.equal(b.timers.size, 0);
});

test('detection failures stop the camera and report the error', async () => {
  const stream = makeStream();
  const calls = [];
  const b = browser(async () => stream, async () => { throw new Error('detection failed'); });
  assert.equal(await b.api.startQr('video', reference(calls), 8), null);
  await b.tick();
  assert.equal(stream.track.stopped, true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], 'OnQrFailed');
  assert.match(calls[0][1], /detection failed/);
  assert.equal(calls[0][2], 8);
});

test('a failed error callback is logged without an unhandled rejection', async () => {
  const stream = makeStream();
  const b = browser(async () => stream, async () => { throw new Error('detection failed'); });
  assert.equal(await b.api.startQr('video', { invokeMethodAsync: async () => { throw new Error('callback failed'); } }, 9), null);
  await b.tick();
  assert.equal(stream.track.stopped, true);
  assert.equal(b.errors.length, 1);
  assert.match(b.errors[0][0], /通知できません/);
});

test('Safari jsQR fallback detects and reports the component version', async () => {
  const stream = makeStream();
  const calls = [];
  const pixels = new Uint8ClampedArray([1, 2, 3, 4]);
  const context = { drawImage() {}, getImageData: () => ({ data: pixels, width: 1, height: 1 }) };
  const b = browser(async () => stream, () => [], {
    native: false,
    context,
    jsQR: (data, width, height) => {
      assert.deepEqual([...data], [1, 2, 3, 4]);
      assert.equal(width, 1);
      assert.equal(height, 1);
      return { data: 'safari-qr' };
    }
  });
  assert.equal(await b.api.startQr('video', reference(calls), 10), null);
  await b.tick();
  assert.deepEqual(calls, [['OnQrScanned', 'safari-qr', 10]]);
  assert.equal(stream.track.stopped, true);
});

test('jsQR fallback without a canvas context fails and releases the stream', async () => {
  const stream = makeStream();
  const calls = [];
  const b = browser(async () => stream, () => [], {
    native: false,
    context: null,
    jsQR: () => ({ data: 'unused' })
  });
  const result = await b.api.startQr('video', reference(calls), 11);
  assert.match(result, /画像を準備できません/);
  assert.equal(stream.track.stopped, true);
  assert.equal(b.video.srcObject, null);
  assert.equal(b.timers.size, 0);
  assert.equal(calls.length, 0);
});
