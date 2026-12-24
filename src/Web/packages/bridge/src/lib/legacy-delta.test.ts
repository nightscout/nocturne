import { describe, it, expect, vi, afterEach } from 'vitest';
import { ddataDocuments, deltaEntry, legacyFamilies, oldestFirst, LegacyDeltaBuffer, LEGACY_DELTA_WINDOW_MS } from './legacy-delta.js';

describe('legacyFamilies', () => {
  it('names each v1 collection once for the v1 and V4 categories that feed it', () => {
    expect(legacyFamilies(['entries', 'glucose', 'care', 'heartrate'])).toEqual(['entries', 'treatments']);
  });

  it('names food for a credential that may read it', () => {
    expect(legacyFamilies(['food', 'settings'])).toEqual(['food']);
  });
});

describe('ddataDocuments', () => {
  it('dates each document and orders them oldest first, dropping what is not a document', () => {
    expect(ddataDocuments('devicestatus', [
      { _id: 'b', created_at: '2026-11-14T00:05:00Z' },
      null,
      { _id: 'a', mills: Date.UTC(2026, 10, 14) },
    ])).toEqual([
      { _id: 'a', mills: Date.UTC(2026, 10, 14) },
      { _id: 'b', created_at: '2026-11-14T00:05:00Z', mills: Date.UTC(2026, 10, 14, 0, 5) },
    ]);
  });

  it('orders documents that arrive out of order', () => {
    expect(ddataDocuments('devicestatus', [{ _id: 'b', mills: 2 }, { _id: 'c', mills: 3 }, { _id: 'a', mills: 1 }])
      .map((doc) => doc._id)).toEqual(['a', 'b', 'c']);
  });
});

describe('oldestFirst', () => {
  it('orders the records of the full data oldest first, and leaves the rest as served', () => {
    const newestFirst = [{ mills: 3 }, { mills: 2 }, { mills: 1 }];
    const data = { sgvs: newestFirst, treatments: newestFirst, profiles: newestFirst, dbstats: { dataSize: 1 } };

    expect(oldestFirst(data)).toEqual({
      sgvs: [{ mills: 1 }, { mills: 2 }, { mills: 3 }],
      treatments: [{ mills: 1 }, { mills: 2 }, { mills: 3 }],
      profiles: newestFirst,
      dbstats: { dataSize: 1 },
    });
  });
});

describe('oldestFirst, for each kind of entry', () => {
  it.each(['sgvs', 'mbgs', 'cals'])('orders %s oldest first', (key) => {
    expect(oldestFirst({ [key]: [{ mills: 2 }, { mills: 1 }] })).toEqual({ [key]: [{ mills: 1 }, { mills: 2 }] });
  });
});

describe('oldestFirst, for records of one time', () => {
  it('keeps the one the API serves first as the last', () => {
    const { sgvs } = oldestFirst({ sgvs: [{ _id: 'b', mills: 2 }, { _id: 'a', mills: 2 }, { _id: 'c', mills: 1 }] });

    expect(sgvs).toEqual([{ _id: 'c', mills: 1 }, { _id: 'a', mills: 2 }, { _id: 'b', mills: 2 }]);
  });
});

describe('deltaEntry', () => {
  it('reads an entry by its type', () => {
    expect(deltaEntry('create', { colName: 'entries', doc: { type: 'cal', date: 5 } })).toEqual({
      family: 'entries',
      key: 'cals',
      doc: { type: 'cal', date: 5, mills: 5 },
    });
  });

  it('dates a record from created_at when it carries no mills', () => {
    const entry = deltaEntry('create', { colName: 'treatments', doc: { _id: 't1', created_at: '2026-11-14T00:00:00Z' } });

    expect(entry?.doc).toEqual({ _id: 't1', created_at: '2026-11-14T00:00:00Z', mills: Date.UTC(2026, 10, 14) });
  });

  it('dates a reading from dateString when it carries no other time', () => {
    const entry = deltaEntry('create', { colName: 'entries', doc: { _id: 'e1', sgv: 120, dateString: '2026-11-14T00:00:00Z' } });

    expect(entry?.doc).toMatchObject({ _id: 'e1', mills: Date.UTC(2026, 10, 14) });
  });

  it('reports a deleted treatment as a removal', () => {
    expect(deltaEntry('delete', { colName: 'treatments', identifier: 't1', doc: { _id: 't1', mills: 9 } })).toEqual({
      family: 'treatments',
      key: 'treatments',
      doc: { _id: 't1', action: 'remove', mills: 9 },
    });
  });

  it.each([
    ['create', { colName: 'food', doc: { _id: 'f1', name: 'Toast' } }, { _id: 'f1', name: 'Toast' }],
    ['update', { colName: 'food', doc: { _id: 'f1', name: 'Toast' } }, { _id: 'f1', name: 'Toast', action: 'update' }],
    ['delete', { colName: 'food', identifier: 'f1', doc: { _id: 'f1' } }, { _id: 'f1', action: 'remove' }],
    ['delete', { colName: 'food', identifier: 'f1' }, { _id: 'f1', action: 'remove' }],
  ] as const)('puts a food %s in the food delta the way its client merges it', (eventType, event, doc) => {
    expect(deltaEntry(eventType, { ...event })).toEqual({ family: 'food', key: 'food', doc });
  });

  it('names the collection alone for a deleted entry', () => {
    expect(deltaEntry('delete', { colName: 'entries', identifier: 'e1', doc: { _id: 'e1', type: 'sgv' } })).toEqual({
      family: 'entries',
      key: 'sgvs',
    });
  });

  it.each([
    ['glucose', 'sensorGlucose', 'entries', 'sgvs'],
    ['glucose', 'meterGlucose', 'entries', 'mbgs'],
    ['glucose', 'calibration', 'entries', 'cals'],
    ['glucose', 'bgCheck', 'entries', 'treatments'],
    ['device', 'deviceEvent', 'devicestatus', 'treatments'],
    ['device', 'pumpSnapshot', 'devicestatus', 'devicestatus'],
    ['care', 'tempBasal', 'treatments', 'treatments'],
    ['care', 'stateSpan', 'treatments', 'treatments'],
    ['device', 'stateSpan', 'devicestatus', 'treatments'],
  ])('puts a %s %s under the collection a v1 client reads it from', (colName, recordType, family, key) => {
    expect(deltaEntry('create', { colName, recordType, doc: { id: 'x' } })).toEqual({ family, key });
  });

  it('ignores a category no classic client reads', () => {
    expect(deltaEntry('create', { colName: 'heartrate', doc: {} })).toBeNull();
  });
});

describe('LegacyDeltaBuffer', () => {
  afterEach(() => vi.useRealTimers());

  it('keeps tenants and collections apart, and emits each once per window', () => {
    vi.useFakeTimers();
    const emit = vi.fn();
    const buffer = new LegacyDeltaBuffer(emit);

    buffer.add('rhys', 'create', { colName: 'entries', doc: { _id: 'a', sgv: 100, date: 1 } });
    buffer.add('other', 'create', { colName: 'entries', doc: { _id: 'b', sgv: 110, date: 1 } });
    buffer.add('rhys', 'create', { colName: 'profiles', doc: { _id: 'p' } });
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
    buffer.add('rhys', 'create', { colName: 'entries', doc: { _id: 'c', sgv: 120, date: 2 } });
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);

    expect(emit.mock.calls).toEqual([
      ['rhys', 'entries', { delta: true, sgvs: [{ _id: 'a', sgv: 100, date: 1, mills: 1, mgdl: 100 }] }],
      ['other', 'entries', { delta: true, sgvs: [{ _id: 'b', sgv: 110, date: 1, mills: 1, mgdl: 110 }] }],
      ['rhys', 'profiles', { delta: true, profiles: [{ _id: 'p' }] }],
      ['rhys', 'entries', { delta: true, sgvs: [{ _id: 'c', sgv: 120, date: 2, mills: 2, mgdl: 120 }] }],
    ]);
  });

  it('emits nothing once cleared', () => {
    vi.useFakeTimers();
    const emit = vi.fn();
    const buffer = new LegacyDeltaBuffer(emit);

    buffer.add('rhys', 'create', { colName: 'entries', doc: { _id: 'a', sgv: 100, date: 1 } });
    buffer.clear();
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);

    expect(emit).not.toHaveBeenCalled();
  });
});
