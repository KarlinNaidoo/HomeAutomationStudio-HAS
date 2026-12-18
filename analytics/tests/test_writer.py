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
