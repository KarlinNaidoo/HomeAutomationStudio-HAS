"""Batches rows so the database sees few large writes instead of many tiny ones."""

from __future__ import annotations

import asyncio
import logging
from typing import Sequence

from .events import StateRow
from .store import Store

log = logging.getLogger(__name__)


class BatchWriter:
    def __init__(
        self,
        store: Store,
        max_batch: int = 500,
        max_delay: float = 1.0,
        max_buffer: int = 100_000,
        max_attempts: int = 5,
    ) -> None:
        self._store = store
        self._max_attempts = max_attempts
        self._attempts = 0  # consecutive failures of the batch at the head of the buffer
        # flush() is called by the background loop and by API handlers; serialise it so the same
        # rows are never written twice and the buffer is never trimmed by two writers at once.
        self._lock = asyncio.Lock()
        self._max_batch = max_batch
        self._max_delay = max_delay
        self._max_buffer = max_buffer
        self._buffer: list[StateRow] = []
        self._wake = asyncio.Event()
        self._task: asyncio.Task | None = None
        self.written = 0
        self.dropped = 0
        self.failures = 0

    def start(self) -> None:
        self._task = asyncio.create_task(self._run())

    def add(self, rows: Sequence[StateRow]) -> None:
        self._buffer.extend(rows)
        overflow = len(self._buffer) - self._max_buffer
        if overflow > 0:  # database down for a long time: keep the newest data
            del self._buffer[:overflow]
            self.dropped += overflow
        if len(self._buffer) >= self._max_batch:
            self._wake.set()

    @property
    def pending(self) -> int:
        return len(self._buffer)

    async def _run(self) -> None:
        while True:
            try:
                await asyncio.wait_for(self._wake.wait(), timeout=self._max_delay)
            except TimeoutError:
                pass
            self._wake.clear()
            await self.flush()

    async def flush(self, limit: int | None = None, *, from_api: bool = False) -> None:
        """Writes buffered rows. ``limit`` caps how many rows this call writes (API handlers pass the count present
        when they were called, so a steady stream of new rows can't keep a request waiting). ``from_api`` flushes
        never count toward the row-by-row fallback: only the background loop decides that a batch is poisoned."""
        remaining = len(self._buffer) if limit is None else limit
        async with self._lock:
            remaining = min(remaining, len(self._buffer))
            while remaining > 0 and self._buffer:
                # Pop the batch first: add() may append (and trim) while we await the write.
                batch = self._buffer[: min(self._max_batch, remaining)]
                del self._buffer[: len(batch)]
                remaining -= len(batch)
                try:
                    await self._store.write(batch)
                except Exception:
                    self.failures += 1
                    if from_api:
                        log.warning("Writing %d rows for a request failed; the background writer will retry", len(batch))
                        self._requeue(batch)
                        return
                    self._attempts += 1
                    if self._attempts < self._max_attempts:
                        log.exception("Writing %d rows failed; will retry", len(batch))
                        self._requeue(batch)
                        return
                    # The same batch keeps failing: maybe one bad row poisons it. Write row by row
                    # and drop only the rows that still fail, so the pipeline can move on.
                    log.exception("Writing %d rows failed %d times; retrying row by row", len(batch), self._attempts)
                    if not await self._write_rows_individually(batch):
                        return
                    self._attempts = 0
                    continue
                except BaseException:
                    # Cancelled (shutdown, request timeout) mid-write: the rows were taken out of the buffer, so put
                    # them back before letting the cancellation through. At worst they are written twice, never lost.
                    self._requeue(batch)
                    raise
                self._attempts = 0
                self.written += len(batch)

    def _requeue(self, batch: list[StateRow]) -> None:
        self._buffer[:0] = batch
        overflow = len(self._buffer) - self._max_buffer
        if overflow > 0:  # keep the newest data
            del self._buffer[:overflow]
            self.dropped += overflow

    async def _write_rows_individually(self, batch: list[StateRow]) -> bool:
        """Returns False (and requeues the batch) if no single row could be written: the database is
        simply down, so dropping rows would lose good data."""
        ok = 0
        bad: list[StateRow] = []
        for i, r in enumerate(batch):
            try:
                await self._store.write([r])
                ok += 1
            except Exception:
                bad.append(r)
            except BaseException:
                self._requeue(bad + list(batch[i:]))
                self.written += ok
                raise
        if ok == 0 and bad:
            self._attempts = 0  # back to cheap batch retries until the database answers again
            self._requeue(batch)
            return False
        self.written += ok
        if bad:
            self.dropped += len(bad)
            log.error("Dropped %d rows that could not be written: first %r", len(bad), bad[0])
        return True

    async def stop(self) -> None:
        if self._task:
            self._task.cancel()
            try:
                await self._task
            except asyncio.CancelledError:
                pass
        await self.flush()
