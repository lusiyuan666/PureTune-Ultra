import { resizeCoverUrl } from '../cover';
import React, { useEffect, useRef, useState } from 'react';
import {
  Search,
  ChevronDown,
  Disc3,
  ListMusic,
  Bookmark,
  X,
} from 'lucide-react';
import { AccountsState, AlbumItem, ArtistSuggestion, MusicSource, PlaylistItem, RouteView, TrackItem } from '../types';
import { rpc } from '../bridge';

const glyphs: Record<string, string> = {
  discover: 'M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 Z M16.2,7.8 L10.4,10.4 L7.8,16.2 L13.6,13.6 Z',
  daily: 'M4.8,6.4 L19.2,6.4 A1.9,1.9 0 0 1 21.1,8.3 L21.1,18.1 A1.9,1.9 0 0 1 19.2,20 L4.8,20 A1.9,1.9 0 0 1 2.9,18.1 L2.9,8.3 A1.9,1.9 0 0 1 4.8,6.4 Z M2.9,10.6 L21.1,10.6 M7.8,3.6 L7.8,7 M16.2,3.6 L16.2,7',
  roam: 'M6.9,9.3 C4.1,9.3 2.4,10.6 2.4,12 C2.4,13.4 4.1,14.7 6.9,14.7 C9.7,14.7 14.3,9.3 17.1,9.3 C19.9,9.3 21.6,10.6 21.6,12 C21.6,13.4 19.9,14.7 17.1,14.7 C14.3,14.7 9.7,9.3 6.9,9.3 Z',
  cloud: 'M 6.8,18.2 L 17.6,18.2 A 3.6,3.6 0 0 0 18.2,11.1 A 5.2,5.2 0 0 0 8.1,9.3 A 4.1,4.1 0 0 0 6.8,18.2 Z',
  liked: 'M12,20.2 C12,20.2 4,14.8 4,9.2 C4,6.4 6.2,4.4 8.8,4.4 C10.3,4.4 11.4,5.1 12,6.2 C12.6,5.1 13.7,4.4 15.2,4.4 C17.8,4.4 20,6.4 20,9.2 C20,14.8 12,20.2 12,20.2 Z',
  local: 'M3.5,7.2 A1.8,1.8 0 0 1 5.3,5.4 L9.6,5.4 L11.4,7.4 L18.7,7.4 A1.8,1.8 0 0 1 20.5,9.2 L20.5,17.4 A1.8,1.8 0 0 1 18.7,19.2 L5.3,19.2 A1.8,1.8 0 0 1 3.5,17.4 Z',
};

function PaneGlyph({ name }: { name: string }) {
  return (
    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor"
      strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={glyphs[name]} />
      {name === 'daily' && <circle cx="12" cy="15.4" r="2.2" fill="currentColor" stroke="none" />}
    </svg>
  );
}
interface SidebarProps {
  expanded: boolean;
  searchRequest: number;
  onToggleExpanded: (next?: boolean) => void;
  route: RouteView;
  canGoBack: boolean;
  onGoBack: () => void;
  onNavigate: (view: RouteView) => void;
  onStartRoam: () => void;
  onManageLists: () => void;
  onSearchSubmit: (kw: string) => void;
  onPlaySingleTrack: (track: TrackItem) => void;
  activeSource: MusicSource;
  accounts: AccountsState;
  playlists: PlaylistItem[];
  collectedAlbums: AlbumItem[];
  glassEnabled: boolean;
  onSwitchSource: (source: 'Netease' | 'QQ') => void;
  onOpenSettings: (tab?: 'appearance' | 'playback' | 'system' | 'account') => void;
}

export const Sidebar: React.FC<SidebarProps> = React.memo(({
  expanded,
  searchRequest,
  onToggleExpanded,
  route,
  canGoBack,
  onGoBack,
  onNavigate,
  onStartRoam,
  onManageLists,
  onSearchSubmit,
  onPlaySingleTrack,
  activeSource,
  accounts,
  playlists,
  collectedAlbums,
  glassEnabled,
  onSwitchSource,
  onOpenSettings,
}) => {
  const [searchText, setSearchText] = useState('');
  const [searchFocused, setSearchFocused] = useState(false);
  const [suggestData, setSuggestData] = useState<{
    keywords: string[];
    artists: ArtistSuggestion[];
    songs: TrackItem[];
  } | null>(null);
  const readOpen = (k: string) => {
    try { return localStorage.getItem(k) !== '0'; } catch { return true; }
  };
  const [createdOpen, setCreatedOpen] = useState(() => readOpen('pt_sb_created'));
  const [favOpen, setFavOpen] = useState(() => readOpen('pt_sb_fav'));
  const [albumsOpen, setAlbumsOpen] = useState(() => readOpen('pt_sb_albums'));
  const toggleGroup = (key: string, setter: React.Dispatch<React.SetStateAction<boolean>>) => {
    setter((v) => {
      const next = !v;
      try { localStorage.setItem(key, next ? '1' : '0'); } catch {}
      return next;
    });
  };
  const searchInputRef = useRef<HTMLInputElement>(null);
  const suggestSeqRef = useRef(0);

  useEffect(() => {
    if (!expanded) {
      setSearchFocused(false);
      setSuggestData(null);
      return;
    }
    const kw = searchText.trim();
    if (!kw) {
      setSuggestData(null);
      return;
    }
    const seq = ++suggestSeqRef.current;
    const timer = window.setTimeout(() => {
      rpc<{ keywords: string[]; artists: ArtistSuggestion[]; songs: TrackItem[] }>('search.suggest', { keyword: kw })
        .then((res) => {
          if (seq === suggestSeqRef.current) setSuggestData(res);
        })
        .catch(() => {});
    }, 180);
    return () => clearTimeout(timer);
  }, [searchText, expanded, activeSource]);

  const likedPlaylist = playlists.find((p) => p.isLikedPlaylist || (p.source === 'QQ' && p.isMine && p.externalKind === 201));
  const createdPlaylists = playlists.filter((p) => p.isMine && p !== likedPlaylist);
  const favPlaylists = playlists.filter((p) => !p.isMine && p !== likedPlaylist);

  const curAccount = activeSource === 'QQ' ? accounts.qq : accounts.netease;

  const isRouteActive = (kind: RouteView['kind']) => route.kind === kind;
  const isPlaylistActive = (pl: PlaylistItem) =>
    route.kind === 'playlist' &&
    ((pl.externalId && route.playlist.externalId === pl.externalId) || (pl.id > 0 && route.playlist.id === pl.id));
  const isAlbumActive = (al: AlbumItem) =>
    route.kind === 'album' &&
    ((al.externalId && route.album.externalId === al.externalId) || (al.id > 0 && route.album.id === al.id));

  const focusTimer = useRef<number | null>(null);
  const lastRequest = useRef(0);
  const clearFocusTimer = () => {
    if (focusTimer.current !== null) window.clearTimeout(focusTimer.current);
    focusTimer.current = null;
  };
  const focusSearch = () => {
    clearFocusTimer();
    onToggleExpanded(true);
    focusTimer.current = window.setTimeout(() => {
      focusTimer.current = null;
      const input = searchInputRef.current;
      if (!input || input.disabled) return;
      input.focus({preventScroll: true});
      input.select();
    }, 60);
  };
  useEffect(() => {
    if (!expanded) clearFocusTimer();
    else if (lastRequest.current !== searchRequest) {
      lastRequest.current = searchRequest;
      focusSearch();
    }
  }, [expanded, searchRequest]);
  useEffect(() => clearFocusTimer, []);

  const handleSearchKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Enter' && searchText.trim()) {
      onSearchSubmit(searchText.trim());
      onToggleExpanded(false);
    } else if (e.key === 'Escape') {
      onToggleExpanded(false);
    }
  };

  const navClick = (fn: () => void) => {
    fn();
    if (expanded) onToggleExpanded(false);
  };

  const pillWidth = expanded ? 244 : 44;

  return (
    <>
      {/* Backdrop when drawer expanded */}
      <div
        onClick={() => onToggleExpanded(false)}
        className={`fixed inset-0 z-30 transition-opacity duration-200 ${
          expanded ? 'opacity-100 pointer-events-auto bg-black/25' : 'opacity-0 pointer-events-none'
        }`}
      />

      <aside
        style={{
          width: expanded ? 268 : 68,
          borderRadius: '0 10px 10px 0',
          transitionDuration: expanded ? '350ms' : '200ms',
          background: glassEnabled ? 'var(--bg-sidebar-glass)' : 'var(--bg-sidebar)',
          borderRight: expanded && glassEnabled ? '1px solid transparent' : '1px solid var(--border-subtle)',
          boxShadow: expanded ? 'var(--drawer-shadow, 16px 0 42px rgba(0,0,0,0.36))' : 'none',
        }}
        className={`fixed top-0 left-0 bottom-0 z-40 flex flex-col overflow-x-clip overflow-y-hidden transition-[width,box-shadow,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] ${
          glassEnabled ? 'glass-surface' : ''
        }`}
      >
        <div className="w-[268px] h-full flex flex-col pt-3">
          <div className="flex h-[34px] shrink-0 items-center pl-[18px] pr-[10px] mb-[10px]">
            <button
              onClick={() => onToggleExpanded()}
              title="展开 / 收起侧边栏"
              aria-expanded={expanded}
              aria-label="展开 / 收起侧边栏"
              className="group/brand size-8 shrink-0 grid place-items-center rounded-[9px] cursor-pointer"
            >
              <span className="relative size-7 overflow-hidden rounded-[7.5px] transition-transform duration-150 ease-out group-hover/brand:scale-105 group-active/brand:scale-95 motion-reduce:transition-none">
                {/* 256px 图标四周各有 10px 透明留白，保持可见图案为 28px。 */}
                <img src="./app.ico" alt="" draggable={false} width={28} height={28}
                  className="absolute inset-0 size-full scale-[1.08475] pointer-events-none" />
              </span>
            </button>
            <span
              aria-hidden={!expanded}
              className={`ml-[10px] flex-1 text-[15px] font-bold transition-opacity ease-out ${
                expanded ? 'opacity-100 duration-[180ms]' : 'opacity-0 pointer-events-none duration-100'
              }`}
            >
              PureTune
            </span>
            <button
              onClick={() => navClick(onGoBack)}
              disabled={!expanded || !canGoBack}
              aria-hidden={!expanded}
              title="返回上一页"
              className={`size-7 shrink-0 rounded-lg grid place-items-center transition-[opacity,background-color] ease-out ${
                expanded ? 'duration-[180ms]' : 'opacity-0 pointer-events-none duration-100'
              } ${expanded && !canGoBack ? 'opacity-[0.35]' : ''} enabled:hover:bg-[var(--bg-hover)] enabled:cursor-pointer`}
            >
              <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                strokeWidth="1.9" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                <path d="M13.6,5.5 L7,12 L13.6,18.5 M7,12 L20,12" />
              </svg>
            </button>
          </div>

          {/* Search Row */}
          <div className="h-9 mb-[7px] px-3 flex items-center shrink-0 relative">
            {/* Collapsed search icon (exact centered 68px rail alignment at X=34px) */}
            <button
              onClick={focusSearch}
              title="搜索 (Ctrl+F)"
              className={`w-[44px] h-9 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] transition-opacity duration-150 cursor-pointer absolute left-3 ${
                expanded ? 'opacity-0 pointer-events-none' : 'opacity-100'
              }`}
            >
              <Search className="w-[15px] h-[15px] text-[var(--text-primary)]" strokeWidth={1.85} />
            </button>

            {/* Expanded search field + live suggestions dropdown */}
            <div
              className={`w-full h-[34px] rounded-full border border-[var(--border-subtle)] bg-[var(--bg-surface)] flex items-center px-3 gap-2 transition-opacity duration-200 relative ${
                expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
              }`}
            >
              <Search className="w-3.5 h-3.5 text-[var(--text-secondary)] shrink-0" strokeWidth={1.9} />
              <input
                ref={searchInputRef}
                value={searchText}
                onFocus={() => setSearchFocused(true)}
                onBlur={() => setTimeout(() => setSearchFocused(false), 160)}
                onChange={(e) => setSearchText(e.target.value)}
                onKeyDown={handleSearchKeyDown}
                placeholder="搜索歌曲、歌手、歌单..."
                className="w-full bg-transparent outline-none text-[12.5px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)]"
              />
              {searchText && (
                <button
                  onClick={() => {
                    setSearchText('');
                    setSuggestData(null);
                  }}
                  className="text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
                >
                  <X className="w-3.5 h-3.5" />
                </button>
              )}
            </div>
          </div>

          {/* Primary Nav */}
          <nav className="px-3 space-y-1 shrink-0">
            {[
              {
                key: 'discover',
                label: '主页',
                active: isRouteActive('discover'),
                onClick: () => navClick(() => onNavigate({ kind: 'discover' })),
              },
              {
                key: 'daily',
                label: '每日推荐',
                active: isRouteActive('daily'),
                onClick: () => navClick(() => onNavigate({ kind: 'daily' })),
              },
              {
                key: 'roam',
                label: '歌曲漫游',
                active: false,
                onClick: () => navClick(onStartRoam),
              },
              ...(activeSource === 'Netease'
                ? [
                    {
                      key: 'cloud',
                      label: '音乐云盘',
                      active: isRouteActive('cloud'),
                      onClick: () => navClick(() => onNavigate({ kind: 'cloud' })),
                    },
                  ]
                : []),
              {
                key: 'liked',
                label: '我喜欢的音乐',
                active: likedPlaylist ? isPlaylistActive(likedPlaylist) : false,
                onClick: () => {
                  if (likedPlaylist) navClick(() => onNavigate({ kind: 'playlist', playlist: likedPlaylist }));
                  else onOpenSettings('account');
                },
              },
              {
                key: 'playlist-manager',
                label: '新建 / 本机歌单',
                active: false,
                onClick: () => navClick(onManageLists),
              },
              {
                key: 'local',
                label: '本地音乐',
                active: isRouteActive('local'),
                onClick: () => navClick(() => onNavigate({ kind: 'local' })),
              },
            ].map((item) => {

  return (
                <button
                  key={item.key}
                  onClick={item.onClick}
                  title={item.label}
                  style={{ width: pillWidth }}
                  className={`relative h-9 rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                    item.active ? 'bg-[var(--bg-hover)] text-[var(--text-primary)] font-medium' : 'hover:bg-[var(--bg-hover)] text-[var(--text-primary)]'
                  }`}
                >
                  {/* Accent active bar */}
                  <span
                    className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity duration-200 ${
                      item.active ? 'opacity-100' : 'opacity-0'
                    }`}
                  />
                  <span className="w-[44px] flex items-center justify-center shrink-0">
                    {item.key === 'playlist-manager' ? <ListMusic size={17} /> : <PaneGlyph name={item.key} />}
                  </span>
                  <span
                    className={`nav-label truncate transition-opacity duration-200 ${
                      expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    {item.label}
                  </span>
                </button>
              );
            })}
          </nav>

          {/* Scrollable Library Groups */}
          <div className="flex-1 overflow-y-auto overflow-x-hidden px-3 mt-1 pb-2 space-y-0.5">
            {(createdPlaylists.length > 0 || favPlaylists.length > 0 || collectedAlbums.length > 0) && (
              <div
                className={`mx-2.5 bg-[var(--border-subtle)] transition-all duration-200 ${
                  expanded ? 'h-px my-2 opacity-100' : 'h-0 my-0 opacity-0'
                }`}
              />
            )}

            {/* Group 1: Created Playlists */}
            {createdPlaylists.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : createdOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  {/* Collapsed rail divider centered at X=34px */}
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <button
                    onClick={() => toggleGroup('pt_sb_created', setCreatedOpen)}
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center hover:bg-[var(--bg-hover)] transition-[opacity,background-color] duration-200 cursor-pointer ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                      <ListMusic className="w-[17px] h-[17px]" strokeWidth={1.75} />
                    </span>
                    <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                      创建的歌单
                    </span>
                    <span className="flex items-center gap-1.5 pr-2.5 shrink-0 text-[var(--text-muted)] group-hover:text-[var(--text-secondary)] transition-colors">
                      <span className="text-[11.5px] font-medium tnum">{createdPlaylists.length}</span>
                      <ChevronDown
                        className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${createdOpen ? '' : '-rotate-90'}`}
                      />
                    </span>
                  </button>
                </div>
                <div className="sidebar-group-collapse" data-open={createdOpen} inert={!createdOpen}>
                  <div className="sidebar-group-inner">
                  <div className="space-y-0.5 mt-0.5 mb-1.5">
                    {createdPlaylists.map((pl) => {
                      const active = isPlaylistActive(pl);

  return (
                        <button
                          key={`cr-${pl.source}-${pl.id}-${pl.externalId}`}
                          onClick={() => navClick(() => onNavigate({ kind: 'playlist', playlist: pl }))}
                          title={pl.name}
                          style={{ width: pillWidth }}
                          className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                            active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                          <span
                            className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity ${
                              active ? 'opacity-100' : 'opacity-0'
                            }`}
                          />
                          <div className="w-[44px] flex items-center justify-center shrink-0">
                            <img
                              src={resizeCoverUrl(pl.thumbCoverUrl || pl.coverUrl, 120)}
                              alt=""
                              loading="eager"
                              decoding="async"
                              className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
                            />
                          </div>
                          <div
                            className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
                              expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                            }`}
                          >
                            <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">
                              {pl.name}
                            </div>
                            <div className="caption text-[var(--text-secondary)] leading-tight">
                              {pl.trackCount} 首
                            </div>
                          </div>
                        </button>
                      );
                    })}
                  </div>
                  </div>
                </div>
              </div>
            )}

            {/* Group 2: Collected Playlists */}
            {favPlaylists.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : favOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <button
                    onClick={() => toggleGroup('pt_sb_fav', setFavOpen)}
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center hover:bg-[var(--bg-hover)] transition-[opacity,background-color] duration-200 cursor-pointer ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                      <Bookmark className="w-[17px] h-[17px]" strokeWidth={1.75} />
                    </span>
                    <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                      收藏的歌单
                    </span>
                    <span className="flex items-center gap-1.5 pr-2.5 shrink-0 text-[var(--text-muted)] group-hover:text-[var(--text-secondary)] transition-colors">
                      <span className="text-[11.5px] font-medium tnum">{favPlaylists.length}</span>
                      <ChevronDown
                        className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${favOpen ? '' : '-rotate-90'}`}
                      />
                    </span>
                  </button>
                </div>
                <div className="sidebar-group-collapse" data-open={favOpen} inert={!favOpen}>
                  <div className="sidebar-group-inner">
                  <div className="space-y-0.5 mt-0.5 mb-1.5">
                    {favPlaylists.map((pl) => {
                      const active = isPlaylistActive(pl);

  return (
                        <button
                          key={`fv-${pl.source}-${pl.id}-${pl.externalId}`}
                          onClick={() => navClick(() => onNavigate({ kind: 'playlist', playlist: pl }))}
                          title={pl.name}
                          style={{ width: pillWidth }}
                          className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                            active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                          <span
                            className={`absolute left-0 w-[3px] h-[16px] rounded-full bg-[var(--accent)] transition-opacity ${
                              active ? 'opacity-100' : 'opacity-0'
                            }`}
                          />
                          <div className="w-[44px] flex items-center justify-center shrink-0">
                            <img
                              src={resizeCoverUrl(pl.thumbCoverUrl || pl.coverUrl, 120)}
                              alt=""
                              loading="eager"
                              decoding="async"
                              className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
                            />
                          </div>
                          <div
                            className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
                              expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                            }`}
                          >
                            <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">
                              {pl.name}
                            </div>
                            <div className="caption text-[var(--text-secondary)] leading-tight">
                              {pl.trackCount} 首
                            </div>
                          </div>
                        </button>
                      );
                    })}
                  </div>
                  </div>
                </div>
              </div>
            )}

            {/* Group 3: Collected Albums */}
            {collectedAlbums.length > 0 && (
              <div>
                <div
                  className={`relative flex items-center transition-[height,opacity] duration-200 ${
                    expanded
                      ? 'h-9 opacity-100'
                      : albumsOpen
                        ? 'h-[18px] opacity-100'
                        : 'h-0 opacity-0 overflow-hidden pointer-events-none'
                  }`}
                >
                  <div
                    className={`w-[24px] h-[1px] bg-[var(--border-strong)] ml-[10px] transition-opacity duration-200 ${
                      expanded ? 'opacity-0' : 'opacity-70'
                    }`}
                  />
                  <button
                    onClick={() => toggleGroup('pt_sb_albums', setAlbumsOpen)}
                    style={{ width: pillWidth }}
                    className={`group absolute inset-y-0 left-0 rounded-[6px] flex items-center hover:bg-[var(--bg-hover)] transition-[opacity,background-color] duration-200 cursor-pointer ${
                      expanded ? 'opacity-100 pointer-events-auto' : 'opacity-0 pointer-events-none'
                    }`}
                  >
                    <span className="w-[44px] flex items-center justify-center shrink-0 text-[var(--text-secondary)] group-hover:text-[var(--text-primary)] transition-colors">
                      <Disc3 className="w-[17px] h-[17px]" strokeWidth={1.75} />
                    </span>
                    <span className="flex-1 text-left text-[13px] font-medium text-[var(--text-primary)]/90 group-hover:text-[var(--text-primary)] truncate">
                      收藏的专辑
                    </span>
                    <span className="flex items-center gap-1.5 pr-2.5 shrink-0 text-[var(--text-muted)] group-hover:text-[var(--text-secondary)] transition-colors">
                      <span className="text-[11.5px] font-medium tnum">{collectedAlbums.length}</span>
                      <ChevronDown
                        className={`w-3.5 h-3.5 transition-transform duration-300 ease-[cubic-bezier(0.22,1,0.36,1)] ${albumsOpen ? '' : '-rotate-90'}`}
                      />
                    </span>
                  </button>
                </div>
                <div className="sidebar-group-collapse" data-open={albumsOpen} inert={!albumsOpen}>
                  <div className="sidebar-group-inner">
                  <div className="space-y-0.5 mt-0.5 mb-1.5">
                    {collectedAlbums.map((al) => {
                      const active = isAlbumActive(al);

  return (
                        <button
                          key={`al-${al.source}-${al.id}-${al.externalId}`}
                          onClick={() => navClick(() => onNavigate({ kind: 'album', album: al }))}
                          title={al.name}
                          style={{ width: pillWidth }}
                          className={`relative h-[44px] rounded-[5px] flex items-center overflow-hidden transition-[width,background-color] duration-300 ease-[cubic-bezier(0.1,0.9,0.2,1)] cursor-pointer ${
                            active ? 'bg-[var(--bg-hover)]' : 'hover:bg-[var(--bg-hover)]'
                          }`}
                        >
                          {active && <span className="absolute left-0 w-[3px] h-4 rounded-full bg-[var(--accent)]" />}
                          <div className="w-[44px] flex items-center justify-center shrink-0">
                            {al.coverUrl ? (
                              <img
                                src={resizeCoverUrl(al.coverUrl, 120)}
                                alt=""
                                loading="eager"
                                decoding="async"
                                className="w-8 h-8 cover-thumb object-cover bg-[var(--bg-surface)]"
                              />
                            ) : (
                              <div className="w-8 h-8 rounded-[7px] bg-[var(--bg-surface)] flex items-center justify-center">
                                <Disc3 className="w-4 h-4 text-[var(--text-muted)]" />
                              </div>
                            )}
                          </div>
                          <div
                            className={`min-w-0 flex-1 text-left pr-2 transition-opacity duration-200 ${
                              expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                            }`}
                          >
                            <div className="text-[12.5px] text-[var(--text-primary)] truncate leading-snug">
                              {al.name}
                            </div>
                            <div className="caption text-[var(--text-secondary)] truncate leading-tight">
                              {al.artistName}
                            </div>
                          </div>
                        </button>
                      );
                    })}
                  </div>
                  </div>
                </div>
              </div>
            )}
          </div>

          {/* Account and platform switch */}
          <div className="px-2.5 pb-2.5 pt-1.5 border-t border-[var(--border-subtle)] shrink-0">

            <div className="h-[46px] flex items-center">
              <button
                onClick={() => onOpenSettings('account')}
                title="账号管理"
                className="w-[48px] h-[44px] flex items-center justify-center shrink-0 relative cursor-pointer"
              >
                {curAccount.avatarUrl ? (
                  <img
                    src={curAccount.avatarUrl}
                    alt=""
                    className="w-8 h-8 rounded-full object-cover ring-1 ring-[var(--border-strong)]"
                  />
                ) : (
                  <div className="w-8 h-8 rounded-full bg-[var(--accent-soft)] text-[var(--accent)] flex items-center justify-center text-xs font-bold">
                    {activeSource === 'QQ' ? 'Q' : '云'}
                  </div>
                )}
                <span
                  className={`absolute right-1.5 bottom-1.5 w-3.5 h-3.5 rounded-full text-[8px] font-bold flex items-center justify-center text-white shadow ${
                    activeSource === 'QQ' ? 'bg-[#1CC466]' : 'bg-[#FA2D48]'
                  }`}
                >
                  {activeSource === 'QQ' ? 'Q' : '网'}
                </span>
              </button>

              <div
                onClick={() => onOpenSettings('account')}
                className={`min-w-0 flex-1 cursor-pointer transition-opacity duration-200 ${
                  expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                }`}
              >
                <div className="text-[12.5px] font-semibold text-[var(--text-primary)] truncate">
                  {curAccount.isLoggedIn ? curAccount.nickname : '未登录'}
                </div>
                <div className="caption text-[var(--text-secondary)] truncate">
                  {curAccount.isLoggedIn
                    ? curAccount.vipLabel || (activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐')
                    : '点击扫码登录'}
                </div>
              </div>

              <div
                className={`flex items-center gap-1 pr-1.5 transition-opacity duration-200 ${
                  expanded ? 'opacity-100' : 'opacity-0 pointer-events-none'
                }`}
              >
                <button
                  onClick={() => onSwitchSource('Netease')}
                  title="切换到网易云音乐"
                  className={`px-1.5 py-0.5 rounded text-[10px] font-semibold cursor-pointer transition-all ${
                    activeSource === 'Netease'
                      ? 'bg-[#FA2D48] text-white'
                      : 'bg-[var(--bg-surface)] text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                  }`}
                >
                  网易
                </button>
                <button
                  onClick={() => onSwitchSource('QQ')}
                  title="切换到 QQ 音乐"
                  className={`px-1.5 py-0.5 rounded text-[10px] font-semibold cursor-pointer transition-all ${
                    activeSource === 'QQ'
                      ? 'bg-[#1CC466] text-white'
                      : 'bg-[var(--bg-surface)] text-[var(--text-secondary)] hover:text-[var(--text-primary)]'
                  }`}
                >
                  QQ
                </button>
              </div>
            </div>
          </div>
        </div>
      </aside>

      {/* Floating Search Suggest Dropdown (matches v1.3.1 296px popup with 34x34 circular artist avatars & 34x34 rounded song covers) */}
      {expanded &&
        searchFocused &&
        suggestData &&
        (suggestData.keywords.length > 0 || suggestData.artists.length > 0 || suggestData.songs.length > 0) && (
          <div
            style={{
              background: 'var(--panel-bg, var(--bg-modal))',
              border: '1px solid var(--border-strong)',
              boxShadow: '0 16px 40px rgba(0,0,0,0.36)',
            }}
            className="fixed left-[12px] top-[98px] w-[296px] z-50 rounded-[14px] p-1.5 max-h-[460px] overflow-y-auto space-y-0.5 glass-panel popover-enter"
          >
            {suggestData.keywords.slice(0, 4).map((kw) => (
              <button
                key={`skw-${kw}`}
                onMouseDown={(e) => {
                  e.preventDefault();
                  setSearchText(kw);
                  setSearchFocused(false);
                  onSearchSubmit(kw);
                  onToggleExpanded(false);
                }}
                className="w-full px-2.5 py-[7px] rounded-lg flex items-center gap-2 text-[12.5px] text-[var(--text-primary)] hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors"
              >
                <Search className="w-3.5 h-3.5 text-[var(--text-muted)] shrink-0" />
                <span className="truncate">{kw}</span>
              </button>
            ))}

            {suggestData.artists.length > 0 && (
              <div className="pt-1 space-y-0.5">
                {suggestData.artists.slice(0, 4).map((ar) => (
                  <button
                    key={`sar-${ar.id}-${ar.externalId}`}
                    onMouseDown={(e) => {
                      e.preventDefault();
                      setSearchFocused(false);
                      onNavigate({
                        kind: 'artist',
                        id: ar.id,
                        externalId: ar.externalId,
                        name: ar.name,
                        source: ar.source,
                      });
                      onToggleExpanded(false);
                    }}
                    className="w-full px-2 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors"
                  >
                    <div className="w-[34px] h-[34px] rounded-full overflow-hidden bg-[var(--bg-surface)] shrink-0 flex items-center justify-center">
                      {ar.avatarUrl ? (
                        <img
                          src={resizeCoverUrl(ar.avatarUrl, 120)}
                          alt=""
                          decoding="async"
                          className="w-full h-full object-cover"
                        />
                      ) : (
                        <span className="text-[12px] font-semibold text-[var(--text-secondary)]">
                          {ar.name?.[0] || '艺'}
                        </span>
                      )}
                    </div>
                    <div className="min-w-0 flex-1">
                      <div className="text-[13px] font-semibold text-[var(--text-primary)] truncate leading-snug">{ar.name}</div>
                      <div className="text-[11px] text-[var(--text-secondary)] leading-snug">艺人</div>
                    </div>
                  </button>
                ))}
              </div>
            )}

            {suggestData.songs.length > 0 && (
              <div className="pt-1 space-y-0.5">
                {suggestData.songs.slice(0, 4).map((s) => {
                  const thumb = resizeCoverUrl(s.thumbCoverUrl || s.coverUrl, 120);
                  return (
                    <button
                      key={`ssong-${s.id}-${s.externalId}`}
                      onMouseDown={(e) => {
                        e.preventDefault();
                        setSearchFocused(false);
                        onPlaySingleTrack(s);
                        onToggleExpanded(false);
                      }}
                      className="w-full px-2 py-1.5 rounded-lg flex items-center gap-2.5 hover:bg-[var(--bg-hover)] text-left cursor-pointer transition-colors group"
                    >
                      <div className="w-[34px] h-[34px] rounded-[8.5px] overflow-hidden bg-[var(--bg-surface)] shrink-0 flex items-center justify-center">
                        {thumb ? (
                          <img
                            src={thumb}
                            alt=""
                            decoding="async"
                            className="w-full h-full object-cover"
                          />
                        ) : (
                          <Disc3 className="w-4 h-4 text-[var(--text-muted)]" />
                        )}
                      </div>
                      <div className="min-w-0 flex-1">
                        <div className="text-[12.5px] font-semibold text-[var(--text-primary)] truncate leading-snug">{s.name}</div>
                        <div className="text-[11px] text-[var(--text-secondary)] truncate leading-snug">歌曲 · {s.artists}</div>
                      </div>
                    </button>
                  );
                })}
              </div>
            )}
          </div>
        )}
    </>
  );
});
