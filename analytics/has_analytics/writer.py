"""Batches rows so the database sees few large writes instead of many tiny ones."""

from __future__ import annotations

import asyncio
import logging
from typing import Sequence

from .events import StateRow
from .store import Store

log = logging.getLogger(__name__)


class BatchWriter:
    def __init__(self, store: Store, max_batch: int = 500, max_delay: float = 1.0, max_buffer: int = 100_000) -> None:
        self._store = store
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

    async def flush(self) -> None:
        while self._buffer:
            batch = self._buffer[: self._max_batch]
            try:
                await self._store.write(batch)
            except Exception:  # keep rows and retry on the next cycle
                self.failures += 1
                log.exception("Writing %d rows failed; will retry", len(batch))
                return
            del self._buffer[: len(batch)]
            self.written += len(batch)

    async def stop(self) -> None:
        if self._task:
            self._task.cancel()
            try:
                await self._task
            except asyncio.CancelledError:
                pass
        await self.flush()
