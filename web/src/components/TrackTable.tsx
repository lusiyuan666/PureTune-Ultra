import { observeSize } from '../windowEvents';
import { resizeCoverUrl } from '../cover';
import { HeartGlyph } from './HeartGlyph';
import React, { useEffect, useState } from 'react';
import {
  Play,
  Heart,
  ListPlus,
  User,
  Disc3,
  Copy,
  Trash2,
  FolderOpen,
  PlusCircle,
  Music2,
} from 'lucide-react';
import { TrackArtist, TrackItem } from '../types';

interface TrackTableProps {
  tracks: TrackItem[];
  currentTrack: TrackItem | null;
  isPlaying: boolean;
  isLoading: boolean;

  canRemove?: boolean;
  removeLabel?: string;
  onPlay: (track: TrackItem, queue: TrackItem[]) => void;
  onInsertNext: (track: TrackItem) => void;
  onToggleLike: (track: TrackItem) => void;
  onAddToPlaylist: (track: TrackItem) => void;
  onRemoveTrack?: (track: TrackItem) => void;
  onOpenArtist: (artist: TrackArtist) => void;
  onOpenAlbum: (track: TrackItem) => void;
  onOpenLocalFolder?: (track: TrackItem) => void;
}

interface MenuState {
  x: number;
  y: number;
  track: TrackItem;
}

type RowProps = Pick<TrackTableProps, 'tracks' | 'onPlay' | 'onToggleLike' | 'onOpenArtist' | 'onOpenAlbum' | 'isPlaying' | 'isLoading'> & {
  track: TrackItem;
  idx: number;
  staggerIdx: number;
  active: boolean;
  openContextMenu: (e: React.MouseEvent, track: TrackItem) => void;
};

function artistsOf(track: TrackItem): TrackArtist[] {
  if (track.artistList?.length) return track.artistList;
  return track.artists.split('/').map(name => name.trim()).filter(Boolean).map((name, i) => ({
    name, source: track.source, id: i ? 0 : track.primaryArtistId || 0,
    externalId: i ? '' : track.externalArtistId || '',
  }));
}

const TrackRow = React.memo(function TrackRow({
  track, idx, staggerIdx, tracks, active, isPlaying, isLoading, onPlay, onToggleLike, onOpenArtist, onOpenAlbum, openContextMenu,
}: RowProps) {
  const animateStyle = staggerIdx >= 0 && staggerIdx < 18
    ? { '--delay': `${staggerIdx * 30}ms` } as React.CSSProperties : undefined;
  return (
    <div
      data-active-track={active ? 'true' : undefined}
      onMouseDown={e => { if (e.detail > 1) e.preventDefault(); }}
      onDoubleClick={() => onPlay(track, tracks)}
      onContextMenu={(e) => openContextMenu(e, track)}
      style={animateStyle}
      className={`group select-none track-row-perf relative h-[54px] px-2.5 rounded-[10px] grid grid-cols-[30px_52px_minmax(0,1.53fr)_minmax(0,1fr)_36px_54px] items-center ${
        staggerIdx >= 0 && staggerIdx < 18 ? 'entry-row' : ''
      } ${active ? 'bg-[var(--bg-surface)]' : 'hover:bg-[var(--bg-hover)]'}`}
    >
      {/* Track index / Equalizer / Hover play (zero-reflow opacity swap!) */}
      <div className="relative h-7 flex items-center justify-center">
        {active && (isPlaying || isLoading) ? (
          <div style={{ contain: 'strict', willChange: 'transform' }} className="w-4 h-3.5 flex items-end justify-center gap-[2.5px]">
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '0ms' }} />
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '180ms' }} />
            <span className="w-[2.5px] h-full rounded-full bg-[var(--accent)] eq-bar" style={{ animationDelay: '340ms' }} />
          </div>
        ) : (
          <>
            <span
              className={`text-[12px] tnum group-hover:opacity-0 ${
                active ? 'text-[var(--accent)] font-semibold' : 'text-[var(--text-muted)]'
              }`}
            >
              {String(idx + 1).padStart(2, '0')}
            </span>
            <button
              onClick={() => onPlay(track, tracks)}
              className="absolute inset-0 flex items-center justify-center text-[var(--text-primary)] opacity-0 group-hover:opacity-100 cursor-pointer"
            >
              <Play className="w-3.5 h-3.5 fill-current ml-0.5" />
            </button>
          </>
        )}
      </div>

      {/* 40x40 crisp cover */}
      <div
        onClick={() => onPlay(track, tracks)}
        className="w-10 h-10 rounded-[7px] overflow-hidden bg-[var(--bg-surface)] shrink-0 cursor-pointer cover-frame"
      >
        {track.thumbCoverUrl || track.coverUrl ? (
          <img
            src={resizeCoverUrl(track.thumbCoverUrl || track.coverUrl, 120)}
            alt=""
            loading={idx < 28 ? 'eager' : 'lazy'}
            decoding="async"
            className="w-full h-full object-cover"
          />
        ) : (
          <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
            <Music2 className="w-4 h-4" />
          </div>
        )}
      </div>

      {/* Title + VIP + Artist */}
      <div className="min-w-0 pr-2">
        <div className="flex items-center gap-1.5 min-w-0">
          <span
            className={`song-title truncate ${
              active ? 'text-[var(--accent)]' : 'text-[var(--text-primary)]'
            }`}
          >
            {track.name}
          </span>
          {track.fee === 1 && (
            <span className="px-1 py-[0.5px] rounded caption font-semibold bg-[var(--accent-soft)] text-[var(--accent)] shrink-0">
              VIP
            </span>
          )}
        </div>
        <div className="song-meta truncate max-w-full text-left" onDoubleClick={e => e.stopPropagation()}>
          {artistsOf(track).map((artist, i) => (
            <React.Fragment key={i}>
              {i > 0 && ' / '}
              <button className="hover:text-[var(--text-primary)] transition-colors cursor-pointer disabled:cursor-default disabled:hover:text-[var(--text-secondary)]"
                disabled={artist.source === 'Local'} onClick={e => { e.stopPropagation(); onOpenArtist(artist); }}>
                {artist.name}
              </button>
            </React.Fragment>
          ))}
        </div>
      </div>

      {/* Album */}
      <div className="song-meta min-w-0 pr-2" onDoubleClick={e => e.stopPropagation()}>
        <button
          disabled={track.source === 'Local' || (!track.albumId && !track.externalAlbumId)}
          onClick={e => { e.stopPropagation(); onOpenAlbum(track); }}
          className="hover:text-[var(--text-primary)] transition-colors truncate max-w-full block text-left cursor-pointer disabled:cursor-default disabled:hover:text-[var(--text-secondary)]"
        >
          {track.album}
        </button>
      </div>

      {/* Like heart */}
      <div className="flex justify-center">
        {track.source !== 'Local' && (
          <button
            onClick={() => onToggleLike(track)}
            className={`w-7 h-7 rounded-lg flex items-center justify-center active:scale-90 transition-transform cursor-pointer ${
              track.isLiked
                ? 'opacity-100'
                : 'opacity-0 group-hover:opacity-80 hover:!opacity-100'
            }`}
          >
            <HeartGlyph
              liked={!!track.isLiked}
              className={`w-[14px] h-[14px] ${
                track.isLiked ? 'fill-[#FA2D48] text-[#FA2D48]' : 'text-[var(--text-secondary)]'
              }`}
            />
          </button>
        )}
      </div>

      {/* Duration */}
      <span className="text-[12px] text-[var(--text-muted)] tnum text-right pr-1">
        {track.durationText}
      </span>
    </div>
  );
});

export const TrackTable: React.FC<TrackTableProps> = React.memo(({
  tracks,
  currentTrack,
  isPlaying, isLoading,

  canRemove = false,
  removeLabel = '从歌单中移除',
  onPlay,
  onInsertNext,
  onToggleLike,
  onAddToPlaylist,
  onRemoveTrack,
  onOpenArtist,
  onOpenAlbum,
  onOpenLocalFolder,
}) => {
  const root = React.useRef<HTMLDivElement>(null);
  const count = tracks.length;
  const [range, setRange] = useState({start: 0, end: 32, visibleStart: 0});
  React.useLayoutEffect(() => {
    const table = root.current;
    const viewport = table?.closest<HTMLElement>('.page-scroll');
    if (!viewport || !table) return;
    let previousStart = -1, previousEnd = -1, anchorVisible = 0;
    let tableTop = 0;
    const update = (updateAnchor = false) => {
      const offset = viewport.scrollTop - tableTop;
      const curVisible = Math.min(count, Math.max(0, Math.floor(offset / 54)));
      const anchor = updateAnchor ? curVisible : anchorVisible;
      const start = count > 60 ? Math.min(count, Math.max(0, curVisible - 8)) : 0;
      const end = count > 60 ? Math.min(count, Math.max(16, Math.ceil((offset + viewport.clientHeight) / 54) + 8)) : count;
      if (anchor === anchorVisible && previousStart === start && previousEnd === end) return;
      anchorVisible = anchor;
      previousStart = start;
      previousEnd = end;
      setRange({start, end, visibleStart: anchorVisible});
    };
    const onScroll = () => update(false);
    const measure = () => {
      tableTop = table.getBoundingClientRect().top - viewport.getBoundingClientRect().top + viewport.scrollTop;
      update(true);
    };
    const disconnect = observeSize(measure, viewport, viewport.firstElementChild!);
    if (count > 60) viewport.addEventListener('scroll', onScroll, {passive: true});
    viewport.addEventListener('restore-scroll', measure);
    measure();
    return () => {
      disconnect();
      if (count > 60) viewport.removeEventListener('scroll', onScroll);
      viewport.removeEventListener('restore-scroll', measure);
    };
  }, [count]);
  const start = count > 60 ? Math.min(count, range.start) : 0;
  const end = count > 60 ? Math.min(count, range.end) : count;
  const visibleStart = range.visibleStart;
  const [menu, setMenu] = useState<MenuState | null>(null);

  useEffect(() => {
    if (!menu) return;
    const close = (event: Event) => {
      if (event.target instanceof Element && event.target.closest('[data-track-menu]')) return;
      setMenu(null);
    };
    window.addEventListener('click', close);
    window.addEventListener('scroll', close, true);
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') setMenu(null); };
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('click', close);
      window.removeEventListener('scroll', close, true);
      window.removeEventListener('keydown', onKey);
    };
  }, [menu]);

  const isSame = (a: TrackItem | null, b: TrackItem) =>
    a != null && a.source === b.source && a.id === b.id && a.externalId === b.externalId;

  const openContextMenu = React.useCallback((e: React.MouseEvent, track: TrackItem) => {
    e.preventDefault();
    const x = Math.min(e.clientX, window.innerWidth - 235);
    const y = Math.min(e.clientY, window.innerHeight - 310);
    setMenu({ x: Math.max(8, x), y: Math.max(8, y), track });
  }, []);



  return (
    <div ref={root} data-track-list="" className="select-none pb-[124px]">
      {count > 0 && <div aria-hidden className="h-px bg-[var(--border-subtle)] mx-2.5 mb-1.5" />}
      {start > 0 && <div aria-hidden style={{height: start * 54}} />}
      {tracks.slice(start, end).map((track, index) => {
        const idx = start + index;
        const active = isSame(currentTrack, track);
        return <TrackRow key={`${track.source}-${track.id}-${track.externalId}-${idx}`}
          track={track} idx={idx} staggerIdx={idx - visibleStart} tracks={tracks} active={active} isPlaying={active && isPlaying} isLoading={active && isLoading}
          onPlay={onPlay} onToggleLike={onToggleLike} onOpenArtist={onOpenArtist}
          onOpenAlbum={onOpenAlbum} openContextMenu={openContextMenu} />;
      })}

      {end < count && <div aria-hidden style={{height: (count - end) * 54}} />}

      {/* Theme-aware Right-Click Context Menu */}
      {menu && (
        <div
          data-track-menu=""
          onClick={(e) => e.stopPropagation()}
          style={{
            left: menu.x,
            top: menu.y,
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 18px 44px rgba(0, 0, 0, 0.48)',
          }}
          className="popover-enter fixed z-50 max-h-[min(304px,95vh)] overflow-y-auto w-[224px] rounded-[13px] p-1.5 text-[12.5px] glass-surface"
        >
          {/* Mini preview header */}
          <div className="flex items-center gap-2 px-2 py-1.5 mb-1 border-b border-[var(--border-subtle)]">
            {menu.track.thumbCoverUrl || menu.track.coverUrl ? (
              <img
                src={resizeCoverUrl(menu.track.thumbCoverUrl || menu.track.coverUrl, 120)}
                alt=""
                className="w-8 h-8 rounded-[6px] object-cover shrink-0"
              />
            ) : (
              <div className="w-8 h-8 rounded-[6px] bg-[var(--bg-surface)] flex items-center justify-center shrink-0">
                <Music2 className="w-3.5 h-3.5 text-[var(--text-muted)]" />
              </div>
            )}
            <div className="min-w-0">
              <div className="font-semibold text-[var(--text-primary)] truncate text-[12px]">{menu.track.name}</div>
              <div className="text-[10.5px] text-[var(--text-secondary)] truncate">{menu.track.artists}</div>
            </div>
          </div>

          <button
            onClick={() => {
              onPlay(menu.track, tracks);
              setMenu(null);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            <Play className="w-3.5 h-3.5" /> 立即播放
          </button>

          <button
            onClick={() => {
              onInsertNext(menu.track);
              setMenu(null);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            <ListPlus className="w-3.5 h-3.5" /> 下一首播放
          </button>

          {menu.track.source !== 'Local' && (
            <button
              onClick={() => {
                onToggleLike(menu.track);
                setMenu(null);
              }}
              className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <Heart className={`w-3.5 h-3.5 ${menu.track.isLiked ? 'fill-[#FA2D48] text-[#FA2D48]' : ''}`} />
              {menu.track.isLiked ? '取消喜欢' : '喜欢这首歌'}
            </button>
          )}

          <button onClick={() => { onAddToPlaylist(menu.track); setMenu(null); }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)]">
            <PlusCircle className="w-3.5 h-3.5" /> 收藏到歌单
          </button>

          <div className="my-1 border-t border-[var(--border-subtle)]" />

          {menu.track.source !== 'Local' && (
            <>
              <div className="max-h-28 overflow-y-auto">
                {artistsOf(menu.track).map((artist, i) => (
                  <button key={i} onClick={() => { onOpenArtist(artist); setMenu(null); }}
                    className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer">
                    <User className="size-3.5 shrink-0" /><span className="truncate">查看歌手 · {artist.name}</span>
                  </button>
                ))}
              </div>
              <button
                onClick={() => {
                  onOpenAlbum(menu.track);
                  setMenu(null);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
              >
                <Disc3 className="w-3.5 h-3.5" /> 查看专辑
              </button>
            </>
          )}

          <button
            onClick={() => {
              navigator.clipboard?.writeText(`${menu.track.name} - ${menu.track.artists}`);
              setMenu(null);
            }}
            className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
          >
            <Copy className="w-3.5 h-3.5" /> 复制歌名与歌手
          </button>

          {menu.track.source === 'Local' && onOpenLocalFolder && (
            <button
              onClick={() => {
                onOpenLocalFolder(menu.track);
                setMenu(null);
              }}
              className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] cursor-pointer"
            >
              <FolderOpen className="w-3.5 h-3.5" /> 打开文件所在位置
            </button>
          )}

          {canRemove && onRemoveTrack && (
            <>
              <div className="my-1 border-t border-[var(--border-subtle)]" />
              <button
                onClick={() => {
                  onRemoveTrack(menu.track);
                  setMenu(null);
                }}
                className="w-full px-2.5 py-1.5 rounded-lg flex items-center gap-2.5 text-[#FF4D6A] hover:bg-[#FA2D48]/15 cursor-pointer font-medium"
              >
                <Trash2 className="w-3.5 h-3.5" /> {removeLabel}
              </button>
            </>
          )}
        </div>
      )}
    </div>
  );
});
