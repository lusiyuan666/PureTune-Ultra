import { observeSize } from '../windowEvents';
import { resizeCoverUrl } from '../cover';
import { ArtistLinks } from './ArtistLinks';
import React, { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { X, Music2, Crosshair } from 'lucide-react';
import { TrackArtist, TrackItem } from '../types';

const ROW_HEIGHT = 52;
const OVERSCAN = 8;

interface QueueDrawerProps {
  open: boolean;
  queue: TrackItem[];
  queueSource?: string;
  currentTrack: TrackItem | null;
  onClose: () => void;
  onPlayTrack: (track: TrackItem) => void;
  onEdit: (action: 'clear' | 'move' | 'remove', from: number, to: number) => void;
  onOpenArtist: (artist: TrackArtist) => void;
}

export const QueueDrawer: React.FC<QueueDrawerProps> = ({
  open,
  queue,
  queueSource,
  currentTrack,
  onClose,
  onPlayTrack,
  onEdit,
  onOpenArtist,
}) => {
  const [confirmClear, setConfirmClear] = useState(false);
  useLayoutEffect(() => setConfirmClear(false), [open, queue]);
  const dragQueue = useRef<TrackItem[] | null>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const [range, setRange] = useState({ start: 0, end: 28 });

  const isSame = (a: TrackItem | null, b: TrackItem) =>
    a != null && a.source === b.source && a.id === b.id && a.externalId === b.externalId;

  const currentIndex = useMemo(
    () => (currentTrack ? queue.findIndex((t) => isSame(currentTrack, t)) : -1),
    [queue, currentTrack]
  );

  const scrollToCurrent = useCallback((smooth: boolean) => {
    const el = listRef.current;
    if (!el || currentIndex < 0) return;
    const vh = el.clientHeight || 560;
    const targetTop = Math.max(0, currentIndex * ROW_HEIGHT - (vh - ROW_HEIGHT) / 2);
    if (smooth) el.scrollTo({ top: targetTop, behavior: 'smooth' });
    else el.scrollTop = targetTop;
  }, [currentIndex]);

  useLayoutEffect(() => {
    const el = listRef.current;
    if (!open || !el) return;
    let prevStart = -1;
    let prevEnd = -1;
    const update = () => {
      const top = el.scrollTop;
      const vh = el.clientHeight || 560;
      const start = Math.max(0, Math.floor(top / ROW_HEIGHT) - OVERSCAN);
      const end = Math.min(queue.length, Math.ceil((top + vh) / ROW_HEIGHT) + OVERSCAN);
      if (start === prevStart && end === prevEnd) return;
      prevStart = start;
      prevEnd = end;
      setRange({ start, end });
    };
    // Auto-center currently playing track immediately when opening the queue drawer
    if (currentIndex >= 0) {
      const vh = el.clientHeight || 560;
      el.scrollTop = Math.max(0, currentIndex * ROW_HEIGHT - (vh - ROW_HEIGHT) / 2);
    }
    const disconnect = observeSize(update, el);
    el.addEventListener('scroll', update, { passive: true });
    update();
    return () => {
      disconnect();
      el.removeEventListener('scroll', update);
    };
  }, [open, queue.length]);
  const sourceLabel = queueSource?.trim() || (queue.length > 0 ? '当前歌单' : '暂无队列');

  const start = open ? Math.min(queue.length, range.start) : 0;
  const end = open ? Math.min(queue.length, range.end) : 0;

  return (
    <>
      <div
        onClick={onClose}
        className={`fixed inset-0 z-50 transition-opacity duration-200 ${
          open ? 'opacity-100 pointer-events-auto bg-black/35' : 'opacity-0 pointer-events-none'
        }`}
      />
      <aside
        style={{
          background: 'var(--panel-bg, var(--bg-modal))',
          border: '1px solid var(--border-strong)',
          visibility: open ? 'visible' : 'hidden',
          transitionProperty: 'transform, visibility, background-color',
          transitionDelay: open ? '0ms' : '0ms, 300ms, 0ms',
          transitionDuration: '300ms, 0ms, 160ms',
          transform: open ? 'translateX(0)' : 'translateX(calc(100% + 56px))',
        }}
        className="glass-panel fixed top-[50px] right-[14px] bottom-[90px] rounded-[22px] overflow-hidden z-50 w-[340px] flex flex-col transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] shadow-2xl"
      >
        <div className="px-4 py-3 flex items-center justify-between gap-2 border-b border-[var(--border-subtle)] shrink-0">
          <div className="min-w-0 flex-1">
            <div className="flex items-center gap-2">
              <h3 className="text-[14.5px] font-bold shrink-0">当前播放队列</h3>
              <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">共 {queue.length} 首</span>
            </div>
            <p
              title={sourceLabel}
              className="text-[11.5px] text-[var(--text-secondary)] truncate mt-0.5"
            >
              来源：{sourceLabel}
            </p>
          </div>
          <div className="flex items-center gap-1 shrink-0">
            {queue.length > 0 && <button className="text-xs hover:text-[var(--accent)]" onClick={() => {
              if (confirmClear) onEdit('clear', 0, 0);
              setConfirmClear(!confirmClear);
            }}>{confirmClear ? '确认清空' : '清空'}</button>}
            {confirmClear && <button className="text-xs" onClick={() => setConfirmClear(false)}>取消</button>}
            {currentIndex >= 0 && (
              <button
                onClick={() => scrollToCurrent(true)}
                title="定位当前播放歌曲"
                className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--accent)] transition-colors cursor-pointer"
              >
                <Crosshair className="w-4 h-4" />
              </button>
            )}
            <button
              onClick={onClose}
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <X className="w-4 h-4" />
            </button>
          </div>
        </div>

        <div ref={listRef} className="flex-1 overflow-y-auto p-2">
          {start > 0 && <div aria-hidden style={{ height: start * ROW_HEIGHT }} />}
          {queue.slice(start, end).map((t, offset) => {
            const i = start + offset;
            const active = isSame(currentTrack, t);
            return (
              <div
                key={`q-${t.source}-${t.id}-${t.externalId}-${i}`}
                role="button"
                draggable
                title="拖动排序，或按 Ctrl + 上下方向键移动"
                onDragStart={e => {
                  dragQueue.current = queue;
                  e.dataTransfer.effectAllowed = 'move';
                  e.dataTransfer.setData('application/x-puretune-queue', String(i));
                }}
                onDragOver={e => { if (dragQueue.current === queue) e.preventDefault(); }}
                onDragEnd={() => { dragQueue.current = null; }}
                onDrop={e => {
                  e.preventDefault();
                  const from = parseInt(e.dataTransfer.getData('application/x-puretune-queue'), 10);
                  if (dragQueue.current === queue && queue[from] && from !== i) onEdit('move', from, i);
                  dragQueue.current = null;
                }}
                tabIndex={0}
                onClick={() => onPlayTrack(t)}
                onKeyDown={(e) => {
                  if (e.target !== e.currentTarget) return;
                  if (e.ctrlKey && (e.key === 'ArrowUp' || e.key === 'ArrowDown')) {
                    e.preventDefault();
                    const to = i + (e.key === 'ArrowUp' ? -1 : 1);
                    if (queue[to]) onEdit('move', i, to);
                    return;
                  }
                  if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    onPlayTrack(t);
                  }
                }}
                style={{ height: ROW_HEIGHT }}
                className={`w-full px-2.5 rounded-lg flex items-center gap-2.5 text-left transition-colors cursor-pointer ${
                  active ? 'bg-[var(--accent-soft)]' : 'hover:bg-[var(--bg-hover)]'
                }`}
              >
                {t.thumbCoverUrl || t.coverUrl ? (
                  <img draggable={false}
                    src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                    alt=""
                    loading="lazy"
                    decoding="async"
                    className="w-9 h-9 rounded-[6px] object-cover shrink-0"
                  />
                ) : (
                  <div className="w-9 h-9 rounded-[6px] bg-[var(--bg-surface)] flex items-center justify-center shrink-0">
                    <Music2 className="w-4 h-4 text-[var(--text-muted)]" />
                  </div>
                )}
                <div className="min-w-0 flex-1">
                  <div className={`text-[12.5px] truncate ${active ? 'text-[var(--accent)] font-semibold' : 'text-[var(--text-primary)]'}`}>
                    {t.name}
                  </div>
                  <div className="text-[11px] text-[var(--text-secondary)] truncate">
                    <ArtistLinks
                      track={t}
                      onOpenArtist={(ar) => {
                        onClose();
                        onOpenArtist(ar);
                      }}
                    />
                  </div>
                </div>
                <span className="text-[11px] text-[var(--text-muted)] tnum shrink-0">{t.durationText}</span>
                <button aria-label="移出待播清单" className="shrink-0 px-1 hover:text-[var(--accent)]"
                  onClick={e => { e.stopPropagation(); onEdit('remove', i, i); }}>×</button>
              </div>
            );
          })}
          {end < queue.length && <div aria-hidden style={{ height: (queue.length - end) * ROW_HEIGHT }} />}
        </div>
      </aside>
    </>
  );
};
