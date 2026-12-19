import asyncio
from datetime import datetime, timezone

from has_analytics.events import StateRow
from has_analytics.store import MemoryStore
from has_analytics.writer import BatchWriter


def row(i: int) -> StateRow:
    return StateRow(datetime.now(timezone.utc), "d", "c", float(i), None)


class FlakyStore(MemoryStore):
    def __init__(self):
        super().__init__()
        self.fail = True
        self.calls = 0

    async def write(self, rows):
        self.calls += 1
        if self.fail:
            raise ConnectionError("db down")
        await super().write(rows)


async def test_batches_and_flushes_on_size():
    store = MemoryStore()
    w = BatchWriter(store, max_batch=100, max_delay=10)
    w.start()
    w.add([row(i) for i in range(250)])
    for _ in range(100):
        if w.written >= 200:
            break
        await asyncio.sleep(0.01)
    assert w.written >= 200
    await w.stop()
    assert w.written == 250


async def test_keeps_rows_while_database_is_down_and_recovers():
    store = FlakyStore()
    w = BatchWriter(store, max_batch=10, max_delay=0.01)
    w.add([row(i) for i in range(25)])
    await w.flush()
    assert w.pending == 25 and w.failures == 1
    store.fail = False
    await w.flush()
    assert w.pending == 0 and w.written == 25


async def test_bounded_buffer_drops_oldest():
    w = BatchWriter(MemoryStore(), max_batch=10_000, max_buffer=100)
    w.add([row(i) for i in range(150)])
    assert w.pending == 100 and w.dropped == 50
    await w.flush()


class SlowStore(MemoryStore):
    """Yields during write so concurrent flushes would interleave without a lock."""

    def __init__(self):
        super().__init__()
        self.rows_written = 0

    async def write(self, rows):
        await asyncio.sleep(0.01)
        self.rows_written += len(rows)
        await super().write(rows)


async def test_concurrent_flushes_write_each_row_once():
    store = SlowStore()
    w = BatchWriter(store, max_batch=10, max_delay=10)
    w.add([row(i) for i in range(35)])
    await asyncio.gather(w.flush(), w.flush(), w.flush())
    assert store.rows_written == 35 and w.written == 35 and w.pending == 0


async def test_rows_added_during_write_are_kept():
    store = SlowStore()
    w = BatchWriter(store, max_batch=10, max_delay=10)
    w.add([row(i) for i in range(10)])
    task = asyncio.create_task(w.flush())
    await asyncio.sleep(0)  # flush is now awaiting the store
    w.add([row(i) for i in range(10, 15)])
    await task
    await w.flush()
    assert store.rows_written == 15 and w.pending == 0


class PoisonStore(MemoryStore):
    """Rejects any write containing a row with value 13."""

    async def write(self, rows):
        if any(r.value_num == 13 for r in rows):
            raise ValueError("bad row")
        await super().write(rows)


async def test_poisoned_batch_is_split_and_bad_row_dropped():
    w = BatchWriter(PoisonStore(), max_batch=10, max_delay=10, max_attempts=3)
    w.add([row(i) for i in range(20)])
    for _ in range(3):
        await w.flush()
    assert w.pending == 0
    assert w.written == 19 and w.dropped == 1


async def test_database_down_never_drops_rows_when_splitting():
    store = FlakyStore()
    w = BatchWriter(store, max_batch=10, max_delay=10, max_attempts=2)
    w.add([row(i) for i in range(15)])
    for _ in range(6):
        await w.flush()
    assert w.pending == 15 and w.dropped == 0
    store.fail = False
    await w.flush()
    assert w.written == 15 and w.pending == 0


async def test_cancelled_write_requeues_batch():
    store = SlowStore()
    w = BatchWriter(store, max_batch=10, max_delay=10)
    w.add([row(i) for i in range(10)])
    task = asyncio.create_task(w.flush())
    await asyncio.sleep(0)  # flush is now awaiting the store
    task.cancel()
    try:
        await task
    except asyncio.CancelledError:
        pass
    assert w.pending == 10 and store.rows_written == 0
    await w.flush()
    assert store.rows_written == 10


async def test_api_flush_is_bounded_and_does_not_trigger_row_fallback():
    store = FlakyStore()
    w = BatchWriter(store, max_batch=5, max_delay=10, max_attempts=2)
    w.add([row(i) for i in range(12)])
    for _ in range(5):
        await w.flush(limit=w.pending, from_api=True)
    assert store.calls == 5 and w.pending == 12  # one batch attempt each, never split row by row
    store.fail = False
    await w.flush(limit=7, from_api=True)
    assert w.written == 7 and w.pending == 5


def test_energy_step_rules():
    from has_analytics.store import energy_step

    assert energy_step(10, 12, 1) == 2
    assert energy_step(10, 3, 1) == 3  # reset (below half): counted 3 since
    assert energy_step(100, 99.8, 1) == 0  # restored a slightly older total after power loss: not a reset
    assert energy_step(100, 50, 1) == 0  # exactly half: not a reset
    assert energy_step(100, 49, 10) == 49
    assert energy_step(10, 100, 1) == 0  # 90 kWh in an hour: implausible
