import { searchKey, switchSearch } from './searchRoutes';
import { TrialBadge } from './components/TrialAccess';
import { startTitleDrag } from './windowEvents';
import {flushSync} from 'react-dom';
import type {TrackArtist} from './types';
import { resizeCoverUrl } from './cover';
import { PageScene } from './components/PageScene';
import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Play,
  Shuffle,
  Minus,
  Square,
  X,
  ArrowLeft,
  Settings,
  Sparkles,
  FolderPlus,
  Heart,
  Music2,
  Infinity as InfinityIcon,
  BarChart3,
  Search,
  Crosshair,
  Activity,
} from 'lucide-react';
import {
  AccountsState,
  AlbumItem,
  AppSettingsDto,
  ArtistSuggestion,
  AudioDeviceDto,
  BootstrapPayload,
  EqPresetDto,
  LyricLine,
  MusicSource,
  PlayerStateDto,
  PlaylistItem,
  RouteView,
  TrackItem,
} from './types';
import { onEvent, rpc, send } from './bridge';
import { Sidebar } from './components/Sidebar';
import { PlayerBar } from './components/PlayerBar';
import { TrackTable } from './components/TrackTable';
import { ArtistView, ArtistTracksView, ArtistAlbumsView } from './components/ArtistView';
import { SearchView, SearchMoreView } from './components/SearchView';
import { ArtistLinks } from './components/ArtistLinks';
import { HeadphoneGlyph } from './components/HeadphoneGlyph';
import { LyricsOverlay } from './components/LyricsOverlay';
import { QueueDrawer } from './components/QueueDrawer';
import { SettingsModal, SettingsTab } from './components/SettingsModal';
import {AudioCenterModal} from './components/AudioCenterModal';
import { WhatsNewModal } from './components/WhatsNewModal';
import {useModalPresence} from './components/useModalPresence';

const CHART_EDITORIAL_PALETTE = [
  { bg: 'linear-gradient(140deg, #F65D84 0%, #DF416C 100%)', tint: '#F65D84' },
  { bg: 'linear-gradient(140deg, #0BB875 0%, #07935D 100%)', tint: '#0BB875' },
  { bg: 'linear-gradient(140deg, #6286F5 0%, #4669DC 100%)', tint: '#6286F5' },
  { bg: 'linear-gradient(140deg, #8F6EEA 0%, #714FD4 100%)', tint: '#8F6EEA' },
  { bg: 'linear-gradient(140deg, #F5274C 0%, #CE183A 100%)', tint: '#F5274C' },
  { bg: 'linear-gradient(140deg, #1E7568 0%, #12524A 100%)', tint: '#1E7568' },
  { bg: 'linear-gradient(140deg, #6A3391 0%, #4B1F6C 100%)', tint: '#6A3391' },
  { bg: 'linear-gradient(140deg, #CC5A70 0%, #A94257 100%)', tint: '#CC5A70' },
  { bg: 'linear-gradient(140deg, #3A7AD0 0%, #245BA7 100%)', tint: '#3A7AD0' },
  { bg: 'linear-gradient(140deg, #B56FE6 0%, #8F4AC5 100%)', tint: '#B56FE6' },
];

const INITIAL_PRESET = (() => {
  try {
    const p = new URLSearchParams(window.location.search);
    return p.get('preset') || localStorage.getItem('pt_preset') || 'Obsidian';
  } catch {
    return 'Obsidian';
  }
})();
const INITIAL_IS_DARK = INITIAL_PRESET !== 'RosePaper' && INITIAL_PRESET !== 'Porcelain' && INITIAL_PRESET !== 'WarmSand';

const DEFAULT_SETTINGS: AppSettingsDto = {
  themePreset: INITIAL_PRESET,
  isDark: INITIAL_IS_DARK,
  glassIntensity: 'Off',
  glassOpacity: 1.0,
  crystalGlassMode: false,
  coverAmbientOnHome: true,
  lyricsBackgroundStyle: 'EditorialTone',
  enableLyricBlur: true,
  enableCoverRhythm: true,
  enableLyricsVisualizer: true,
  showLyricsTranslation: true,
  showLyricsRomaji: false,
  enableWordByWordLyrics: true,
  autoHideImmersiveControls: true,
  autoHideOnCoverFocusPage: true,
  pauseFadeMs: 650,
  autoDeviceAudioProfile: true,
  taskbarCoverPreview: true,
  quality: 3,
  neteaseQuality: 3,
  qqQuality: 3,
  eqEnabled: false,
  eqPreset: 'Flat',
  eqBands: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
  spatialMode: 'Off',
  spatialDepth: 0.7,
  spatialClarity: 0.65,
  loudnessNormEnabled: false,
  exclusiveMode: false,
  desktopLyricsVisible: false,
  desktopLyricsOnMinimize: false,
  desktopLyricsClickThrough: false,
  desktopLyricsTopmost: true,
  desktopLyricsImmersiveFade: true,
  enableGlobalHotkeys: false,
  hotkeyPlayPause: 'Ctrl+Shift+Space',
  hotkeyNext: 'Ctrl+Shift+Right',
  hotkeyPrev: 'Ctrl+Shift+Left',
  hotkeyVolUp: 'Ctrl+Shift+Up',
  hotkeyVolDown: 'Ctrl+Shift+Down',
};

const DEFAULT_PLAYER: PlayerStateDto = {
  isLoading: false, canUseHeartbeat: false,
  queueSource: '',
  isPlaying: false,
  track: null,
  positionMs: 0,
  durationMs: 0,
  volume: 0.75,
  isMuted: false,
  playMode: 0,
  quality: 3,
  qualityBadge: '无损音质',
  editorialColor: '#242429',
  accentColor: '#FA2D48',
  chorus: null,
  audioStatus: {
    summary: 'WASAPI 共享 · 待初始化',
    isExclusive: false,
    sampleRate: 48000,
    trackSampleRate: 0,
    deviceName: '',
    anyDsp: false,
  },
};

const DEFAULT_ACCOUNTS: AccountsState = {
  netease: { isLoggedIn: false, userId: 0, nickname: '', avatarUrl: '', isVip: false, isSvip: false, vipLabel: '' },
  qq: { isLoggedIn: false, nickname: '', avatarUrl: '', isVip: false, isSvip: false, vipLabel: '' },
};

function getGreeting(): string {
  const h = new Date().getHours();
  if (h < 6) return '夜深了';
  if (h < 11) return '早上好';
  if (h < 14) return '中午好';
  if (h < 18) return '下午好';
  return '晚上好';
}

function getDateLabel(): string {
  const d = new Date();
  const days = ['星期日', '星期一', '星期二', '星期三', '星期四', '星期五', '星期六'];
  return `${d.getMonth() + 1}月${d.getDate()}日 ${days[d.getDay()]}`;
}

function formatTotalDuration(tracks: TrackItem[]): string {
  const totalSec = Math.floor(tracks.reduce((sum, t) => sum + (t.durationMs || 0), 0) / 1000);
  if (totalSec <= 0) return '';
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  return h > 0 ? `总时长 ${h} 小时 ${m} 分钟` : `总时长 ${Math.max(1, m)} 分钟`;
}

type DiscoverData = {
  source: MusicSource;
  dailyPreview: TrackItem[];
  dailyCount: number;
  featured?: PlaylistItem[];
  charts?: PlaylistItem[];
  offset?: number;
  recommendPlaylists: PlaylistItem[];
  newSongs: TrackItem[];
};

type TrackPage = {
  filter?: string;
  title: string;
  subtitle: string;
  description?: string;
  coverUrl: string;
  tracks: TrackItem[];
  canRemove?: boolean;
  removeLabel?: string;
  playlistId?: number;
  playlistExternalKind?: number;
  playlistSource?: MusicSource;
  isLikedPlaylist?: boolean;
  albumId?: number;
  albumSource?: MusicSource;
  albumArtistName?: string;
  isAlbumCollected?: boolean;
};

type SearchPage = {
  keyword: string;
  tracks: TrackItem[];
  artists: ArtistSuggestion[];
  albums?: AlbumItem[];
  playlists: PlaylistItem[];
};

type ArtistPage = {
  id: number;
  externalId: string;
  source: MusicSource;
  name: string;
  avatarUrl: string;
  briefDesc: string;
  isFollowed: boolean;
  tracks: TrackItem[];
  albums: AlbumItem[];
};

type StatsPage = {
  summaryCards: { label: string; value: string }[];
  rank: { rank: string; countText: string; track: TrackItem }[];
  friends: { rank: string; nickname: string; durationText: string }[];
};
interface PageData {
  home?: DiscoverData;
  list?: TrackPage;
  search?: SearchPage;
  artist?: ArtistPage;
  stats?: StatsPage;
}

function isArtistRoute(view: RouteView): view is Extract<RouteView, { kind: 'artist' | 'artist_tracks' | 'artist_albums' }> {
  return view.kind === 'artist' || view.kind === 'artist_tracks' || view.kind === 'artist_albums';
}

function routeIdentity(view: RouteView) {
  if (isArtistRoute(view)) {
    if (!view.id && !view.externalId) return JSON.stringify([view.kind, view.source, view.name]);
    return JSON.stringify([view.kind, view.source, view.id, view.externalId]);
  }
  const target = view.kind === 'playlist' ? view.playlist : view.kind === 'album' ? view.album : null;
  if (target) return JSON.stringify([view.kind, target.source, target.id, target.externalId]);
  return view.kind === 'search' || view.kind === 'search_more' ? searchKey(view) : view.kind;
}

function dataIdentity(view: RouteView) {
  if (isArtistRoute(view)) {
    if (!view.id && !view.externalId) return JSON.stringify(['artist', view.source, view.name]);
    return JSON.stringify(['artist', view.source, view.id, view.externalId]);
  }
  if (view.kind === 'search_more') return searchKey(view, true);
  return routeIdentity(view);
}

async function loadPage(route: RouteView, source: MusicSource): Promise<PageData> {
  if (route.kind === 'discover') {
    const home = await rpc<DiscoverData>('discover.load');
    if (home.source !== source) throw new Error('音源已切换，请重新加载');
    return {home};
  } else if (route.kind === 'daily') {
    const data = await rpc<any>('daily.load');
    return {list: {
      title: data.title,
      subtitle: data.subtitle,
      coverUrl: data.coverUrl,
      tracks: data.tracks || [],
    }};
  } else if (route.kind === 'playlist') {
    const pl = route.playlist;
    const data = await rpc<any>('playlist.load', {
      id: pl.id,
      externalId: pl.externalId,
      externalKind: pl.externalKind,
      source: pl.source,
      name: pl.name,
      creatorName: pl.creatorName,
    });
    return {list: {
      title: data.name || pl.name,
      subtitle: `${data.creatorName || pl.creatorName || '歌单'} · ${(data.tracks || []).length} 首歌曲`,
      description: data.description,
      coverUrl: data.coverUrl || pl.coverUrl,
      tracks: data.tracks || [],
      canRemove: Boolean(data.isMine),
      removeLabel: '从歌单中移除',
      playlistId: data.id || pl.id,
      playlistExternalKind: data.externalKind ?? pl.externalKind,
      playlistSource: data.source || pl.source,
      isLikedPlaylist: Boolean(pl.isLikedPlaylist || (pl.source === 'QQ' && pl.isMine && pl.externalKind === 201)),
    }};
  } else if (route.kind === 'album') {
    const al = route.album;
    const data = await rpc<any>('album.load', {
      id: al.id,
      externalId: al.externalId,
      source: al.source,
      name: al.name,
      artistName: al.artistName,
      coverUrl: al.coverUrl,
    });
    return {list: {
      title: data.name || al.name,
      subtitle: `专辑 · ${data.artistName || al.artistName} · ${(data.tracks || []).length} 首`,
      coverUrl: data.coverUrl || al.coverUrl,
      tracks: data.tracks || [],
      albumId: data.id || al.id,
      albumSource: data.source || al.source,
      albumArtistName: data.artistName || al.artistName,
      isAlbumCollected: Boolean(data.isCollected),
    }};
  } else if (route.kind === 'cloud') {
    const data = await rpc<any>('cloud.load');
    return {list: {
      title: '音乐云盘',
      subtitle: `网易云音乐云盘 · 共 ${data.totalCount || (data.tracks || []).length} 首`,
      coverUrl: data.tracks?.[0]?.coverUrl || '',
      tracks: data.tracks || [],
    }};
  } else if (route.kind === 'local') {
    const data = await rpc<any>('local.load');
    return {list: {
      title: '本地音乐',
      subtitle: `支持 MP3 / FLAC / WAV / M4A / AAC / OGG / OPUS · 共 ${data.count || 0} 首`,
      coverUrl: data.tracks?.[0]?.coverUrl || '',
      tracks: data.tracks || [],
      canRemove: true,
      removeLabel: '从本地曲库移除',
    }};
  } else if (route.kind === 'search' || route.kind === 'search_more') {
    return {search: await rpc<SearchPage>('search.run', {keyword: route.keyword, source: route.source})};
  } else if (isArtistRoute(route)) {
    return {artist: await rpc<ArtistPage>('artist.load', {
      id: route.id, externalId: route.externalId, name: route.name, source: route.source
    })};
  }
  return {stats: await rpc<StatsPage>('stats.load')};
}
export default function App() {
  const [ready, setReady] = useState(false);
  const [version, setVersion] = useState('1.4.0');
  const [activeSource, setActiveSource] = useState<MusicSource>('Netease');
  const [accounts, setAccounts] = useState<AccountsState>(DEFAULT_ACCOUNTS);
  const [playlists, setPlaylists] = useState<PlaylistItem[]>([]);
  const [collectedAlbums, setCollectedAlbums] = useState<AlbumItem[]>([]);
  const [settings, setSettings] = useState<AppSettingsDto>(DEFAULT_SETTINGS);
  const [player, setPlayer] = useState<PlayerStateDto>(DEFAULT_PLAYER);
  const [lyrics, setLyrics] = useState<LyricLine[]>([]);
  const [eqPresets, setEqPresets] = useState<EqPresetDto[]>([]);
  const [eqFrequencies, setEqFrequencies] = useState<number[]>([31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000]);
  const [audioDevices, setAudioDevices] = useState<AudioDeviceDto[]>([]);
  const [isFullscreen, setIsFullscreen] = useState(false);

  const [sidebarOpen, setSidebarOpen] = useState(false);
  const [whatsNewOpen, setWhatsNewOpen] = useState(false);
  const [sidebarGuideOpen, setSidebarGuideOpen] = useState(false);
  const dismissSidebarGuide = useCallback(() => {
    setSidebarGuideOpen(false);
    try { localStorage.setItem('pt_onboarding_v140_r2', '1'); } catch {}
  }, []);
  const handleCloseWhatsNew = useCallback(() => {
    setWhatsNewOpen(false);
    try { localStorage.setItem('pt_whatsnew_v140', '1'); } catch {}
    let guideSeen = false;
    try { guideSeen = localStorage.getItem('pt_onboarding_v140_r2') === '1'; } catch {}
    if (!guideSeen) {
      window.setTimeout(() => setSidebarGuideOpen(true), 240);
    }
  }, []);
  useEffect(() => {
    if (!ready) return;
    let whatsNewSeen = false;
    let guideSeen = false;
    try {
      whatsNewSeen = localStorage.getItem('pt_whatsnew_v140') === '1';
      guideSeen = localStorage.getItem('pt_onboarding_v140_r2') === '1';
    } catch {}
    if (!whatsNewSeen) {
      const timer = window.setTimeout(() => setWhatsNewOpen(true), 420);
      return () => clearTimeout(timer);
    }
    if (!guideSeen) {
      const timer = window.setTimeout(() => setSidebarGuideOpen(true), 480);
      return () => clearTimeout(timer);
    }
  }, [ready]);
  const [lyricsOpen, setLyricsOpen] = useState(false);
  const [fsPhase, setFsPhase] = useState<'out' | 'in'>();
  const resizingWindow = useRef(false);
  const resizeLyricsWindow = useCallback((fullscreen: boolean) => {
    if (resizingWindow.current) return;
    resizingWindow.current = true;
    const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
    let frame = 0;
    let timer = 0;
    let finished = false;
    const finish = () => {
      finished = true;
      cancelAnimationFrame(frame);
      clearTimeout(timer);
      clearTimeout(watchdog);
      resizingWindow.current = false;
      setFsPhase(undefined);
    };
    const watchdog = window.setTimeout(finish, 1600);
    const resize = async () => {
      try {
        await rpc('window.setFullscreen', { enable: fullscreen });
      } catch {
        if (!finished) finish();
        return;
      }
      if (finished) return;
      if (reduce) { finish(); return; }

      // 宿主完成定位后，等待网页视口连续两帧保持相同尺寸。
      let width = innerWidth, height = innerHeight, stable = 0;
      const settle = () => {
        if (width === innerWidth && height === innerHeight) stable++;
        else { width = innerWidth; height = innerHeight; stable = 0; }
        if (stable < 2) { frame = requestAnimationFrame(settle); return; }
        flushSync(() => setFsPhase('in'));
        timer = window.setTimeout(finish, 250);
      };
      frame = requestAnimationFrame(settle);
    };
    if (reduce) void resize();
    else {
      flushSync(() => setFsPhase('out'));
      timer = window.setTimeout(resize, 110);
    }
  }, []);

  const [queueOpen, setQueueOpen] = useState(false);
  const [queueTracks, setQueueTracks] = useState<TrackItem[]>([]);
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [settingsTab, setSettingsTab] = useState<SettingsTab>('appearance');

  const [history, setHistory] = useState<RouteView[]>([{ kind: 'discover' }]);
  const [navDirection, setNavDirection] = useState<'forward' | 'back'>('forward');
  const route = history[history.length - 1];
  const scrollRef = useRef<HTMLDivElement>(null);

  const homeShelves = useRef<Record<string, HTMLDivElement | null>>({});
  const [changingBatch, setChangingBatch] = useState(false);
  const [collectTrack, setCollectTrack] = useState<TrackItem | null>(null);
  const collectModal = useModalPresence(collectTrack);
  const collecting = collectModal.content;
  const [audioOpen, setAudioOpen] = useState(false);
  const [searchRequest, setSearchRequest] = useState(0);
  const sentQueue = useRef<WeakRef<TrackItem[]> | null>(null);
  const nextPlayId = useRef(0);
  const pendingPlayId = useRef(0);
  const scrollMemory = useRef(new Map<string, number>());
  const insertNext = useCallback((track: TrackItem) => {
    sentQueue.current = null;
    send('player.insertNext', {track});
  }, []);
  const openLocalFolder = useCallback((track: TrackItem) => send('local.openLocation', {path: track.externalId}), []);
  const setQuality = useCallback(async (source: 'Netease' | 'QQ', quality: number) => {
    setSettings(await rpc<AppSettingsDto>('settings.setQualityForSource', {source, quality}));
  }, []);
  const likedPlaylist = playlists.find(p => p.isLikedPlaylist || (p.source === 'QQ' && p.isMine && p.externalKind === 201));
  const [pages, setPages] = useState(() => new Map<string, PageData>());
  const pending = useRef(new Map<string, Promise<PageData>>());
  const recent = useRef<string[]>([]);
  const [failed, setFailed] = useState<{key: string; message: string} | null>(null);
  const [retry, setRetry] = useState(0);
  const accountScope = JSON.stringify([accounts.netease.isLoggedIn, accounts.netease.userId,
    accounts.qq.isLoggedIn, accounts.qq.nickname, accounts.qq.avatarUrl]);
  const key = JSON.stringify([accountScope, activeSource, routeIdentity(route)]);
  const dataKey = JSON.stringify([accountScope, activeSource, dataIdentity(route)]);
  const page = pages.get(dataKey);
  const cached = !!page;
  const discoverData = page?.home;
  const visibleTrackPage = page?.list;
  const visibleSearchData = page?.search;
  const visibleArtistData = page?.artist;
  const statsData = page?.stats;
  const playlistFilter = visibleTrackPage?.filter ?? '';

  // Each handler writes back to the page that initiated the action, even after navigation.
  const patchPage = useCallback((update: (current: PageData) => PageData) => {
    setPages(prev => {
      const current = prev.get(dataKey);
      return current ? new Map(prev).set(dataKey, update(current)) : prev;
    });
  }, [dataKey]);
  const setTrackPageData = useCallback((update: (value: TrackPage) => TrackPage) =>
    patchPage(p => p.list ? {...p, list: update(p.list)} : p), [patchPage]);
  const setPlaylistFilter = (filter: string) => setTrackPageData(cur => ({...cur, filter}));

  const [toast, setToast] = useState<{ msg: string; id: number; leaving?: boolean } | null>(null);
  const toastLeaveTimer = useRef<number | null>(null);
  const toastClearTimer = useRef<number | null>(null);
  const showToast = useCallback((msg: string) => {
    if (toastLeaveTimer.current !== null) window.clearTimeout(toastLeaveTimer.current);
    if (toastClearTimer.current !== null) window.clearTimeout(toastClearTimer.current);
    const id = Date.now();
    setToast({ msg, id, leaving: false });
    toastLeaveTimer.current = window.setTimeout(() => {
      setToast((cur) => (cur?.id === id ? { ...cur, leaving: true } : cur));
    }, 2550);
    toastClearTimer.current = window.setTimeout(() => {
      setToast((cur) => (cur?.id === id ? null : cur));
    }, 2800);
  }, []);

  // Apply theme attribute on root element
  useEffect(() => {
    const preset = settings.themePreset;
    document.documentElement.dataset.preset = preset;
    let themeVal = 'dark';
    if (preset === 'WarmSand') {
      themeVal = 'warm';
      document.documentElement.setAttribute('data-theme', 'warm');
    } else if (preset === 'RosePaper' || preset === 'Porcelain') {
      themeVal = 'light';
      document.documentElement.setAttribute('data-theme', 'light');
    } else {
      document.documentElement.removeAttribute('data-theme');
    }
    try {
      localStorage.setItem('pt_theme', themeVal);
      localStorage.setItem('pt_preset', preset);
    } catch {}
  }, [settings.themePreset]);

  const handleSeek = useCallback((ms: number) => send('player.seek', { positionMs: ms }), []);
  const glassEnabled = settings.glassIntensity !== 'Off';
  const glassMode = !glassEnabled ? 'off' : settings.crystalGlassMode ? 'crystal' : 'frosted';
  const glassAlpha = Math.min(1, Math.max(0.2, settings.glassOpacity ?? 1));

  // Bootstrap & live event subscriptions
  useEffect(() => {
    let mounted = true;
    rpc<BootstrapPayload>('app.bootstrap')
      .then((data) => {
        if (!mounted) return;
        setVersion(data.version || '1.4.0');
        setActiveSource(data.activeSource);
        setAccounts(data.accounts);
        setPlaylists(data.playlists || []);
        setCollectedAlbums(data.collectedAlbums || []);
        setSettings(data.settings);
        setPlayer(data.player);
        setLyrics(data.lyrics || []);
        setEqPresets(data.eqPresets || []);
        if (data.eqFrequencies?.length) setEqFrequencies(data.eqFrequencies);
        setAudioDevices(data.audioDevices || []);
        setIsFullscreen(data.window?.isFullscreen ?? false);
        setReady(true);
      })
      .catch((err) => {
        console.error('Bootstrap failed:', err);
        setReady(true);
      });

    const offs = [
      onEvent<PlayerStateDto>('player.state', (st) => {
        if (pendingPlayId.current && st.clientPlayId !== pendingPlayId.current) return;
        pendingPlayId.current = 0;
        setPlayer(prev => ({...st,
          editorialColor: st.editorialColor || prev.editorialColor,
          deepBaseColor: st.deepBaseColor || prev.deepBaseColor,
        }));
      }),
      onEvent<{
        lines: LyricLine[];
        editorialColor?: string;
        deepBaseColor?: string;
        primaryColor?: string;
        secondaryColor?: string;
        accentColor?: string;
      }>('player.lyrics', (payload) => {
        setLyrics(payload.lines || []);
        if (payload.editorialColor || payload.deepBaseColor) {
          setPlayer((prev) => ({
            ...prev,
            editorialColor: payload.editorialColor || prev.editorialColor,
            deepBaseColor: payload.deepBaseColor || prev.deepBaseColor,
            primaryColor: payload.primaryColor || prev.primaryColor,
            secondaryColor: payload.secondaryColor || prev.secondaryColor,
            accentColor: payload.accentColor || prev.accentColor,
          }));
        }
      }),
      onEvent<{ isMaximized: boolean; isFullscreen: boolean }>('window.state', (ws) => {
        setIsFullscreen(ws.isFullscreen);
      }),
      onEvent<AppSettingsDto>('settings.updated', (s) => setSettings(s)),
      onEvent<{
        activeSource: MusicSource;
        accounts: AccountsState;
        playlists: PlaylistItem[];
        collectedAlbums: AlbumItem[];
        settings: AppSettingsDto;
      }>('library.updated', (lib) => {
        setActiveSource(lib.activeSource);
        setAccounts(lib.accounts);
        setPlaylists(lib.playlists || []);
        setCollectedAlbums(lib.collectedAlbums || []);
        setSettings(lib.settings);
      }),
      onEvent<{ message: string }>('toast', (t) => showToast(t.message)),
      onEvent<any>('playlist.refreshed', (data) => {
        if (!data) return;
        setPages(prev => {
          let changed = false;
          const next = new Map(prev);
          for (const [k, entry] of prev) {
            if (!entry.list) continue;
            const sameSource = (entry.list.playlistSource || '') === (data.source || '');
            const sameId =
              (data.id && entry.list.playlistId === data.id) ||
              (data.externalKind === 201 && entry.list.playlistExternalKind === 201);
            if (sameSource && sameId) {
              const tracks: TrackItem[] = data.tracks || [];
              next.set(k, {
                list: {
                  ...entry.list,
                  title: data.name || entry.list.title,
                  subtitle: `${data.creatorName || '歌单'} · ${tracks.length} 首歌曲`,
                  description: data.description ?? entry.list.description,
                  coverUrl: data.coverUrl || entry.list.coverUrl,
                  tracks,
                },
              });
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }),
    ];

    return () => {
      mounted = false;
      offs.forEach((off) => off());
    };
  }, [showToast]);

  const navigate = useCallback((view: RouteView) => {
    const nextKey = JSON.stringify([accountScope, activeSource, routeIdentity(view)]);
    setNavDirection('forward');
    setHistory(prev => {
      if (routeIdentity(prev[prev.length - 1]) === routeIdentity(view)) return prev;
      scrollMemory.current.delete(nextKey);
      if (prev.length >= 30) return [prev[0], ...prev.slice(-28), view];
      return [...prev, view];
    });
  }, [accountScope, activeSource]);
  const goBack = useCallback(() => {
    setNavDirection('back');
    setHistory(prev => prev.length > 1 ? prev.slice(0, -1) : prev);
  }, []);

  // Global keyboard shortcuts & mouse side back button (XButton1 / Alt+Left)
  useEffect(() => {
    const triggerBackAction = () => {
      if (audioOpen) setAudioOpen(false);
      else if (collectTrack) setCollectTrack(null);
      else if (settingsOpen) setSettingsOpen(false);
      else if (queueOpen) setQueueOpen(false);
      else if (lyricsOpen) {
        if (resizingWindow.current) return;
        if (isFullscreen) resizeLyricsWindow(false);
        else setLyricsOpen(false);
      } else if (sidebarOpen) {
        setSidebarOpen(false);
      } else {
        goBack();
      }
    };
    const onKey = (e: KeyboardEvent) => {
      const tag = (e.target as HTMLElement)?.tagName;
      const inInput = tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT';
      if (e.code === 'Space' && !inInput) {
        e.preventDefault();
        send('player.togglePlay');
      } else if (e.key === 'Escape') {
        if (audioOpen) setAudioOpen(false);
        else if (collectTrack) setCollectTrack(null);
        else if (settingsOpen) setSettingsOpen(false);
        else if (queueOpen) setQueueOpen(false);
        else if (lyricsOpen) {
          if (resizingWindow.current || e.repeat) return;
          if (isFullscreen) resizeLyricsWindow(false);
          else setLyricsOpen(false);
        } else if (sidebarOpen) setSidebarOpen(false);
      } else if (e.altKey && e.key === 'ArrowLeft') {
        e.preventDefault();
        triggerBackAction();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
        e.preventDefault();
        if (!settingsOpen && !audioOpen && !collectTrack && !lyricsOpen) {
          setSidebarOpen(true);
          setSearchRequest(n => n + 1);
        }
      }
    };
    const onMouseDown = (e: MouseEvent) => {
      if (e.button === 3) e.preventDefault();
    };
    const onMouseUp = (e: MouseEvent) => {
      if (e.button === 3) {
        e.preventDefault();
        triggerBackAction();
      }
    };
    window.addEventListener('keydown', onKey);
    window.addEventListener('mousedown', onMouseDown);
    window.addEventListener('mouseup', onMouseUp);
    return () => {
      window.removeEventListener('keydown', onKey);
      window.removeEventListener('mousedown', onMouseDown);
      window.removeEventListener('mouseup', onMouseUp);
    };
  }, [audioOpen, collectTrack, settingsOpen, queueOpen, lyricsOpen, isFullscreen, sidebarOpen, goBack, resizeLyricsWindow]);

  const [covered, setCovered] = useState(false);
  useEffect(() => {
    if (!lyricsOpen) { setCovered(false); return; }
    const timer = window.setTimeout(() => setCovered(true), 580);
    return () => clearTimeout(timer);
  }, [lyricsOpen]);

  // Notify backend when lyrics overlay opens/closes so BASS spectrum timer only runs when visible
  useEffect(() => {
    send('lyrics.setOpen', { open: lyricsOpen });
  }, [lyricsOpen]);

  // Clear per-playlist search filter when switching accounts
  const previousAccount = useRef(accountScope);
  useEffect(() => {
    if (previousAccount.current === accountScope) return;
    previousAccount.current = accountScope;
    pending.current.clear();
    sentQueue.current = null;
    scrollMemory.current.clear();
    recent.current = [];
    setPages(new Map());
  }, [accountScope]);

  useEffect(() => {
    if (!ready) return;
    setFailed(null);
    if (route.kind !== 'discover') {
      recent.current = [dataKey, ...recent.current.filter(k => k !== dataKey)].slice(0, 12);
      const historyKeys = new Set(
        history.map(v => JSON.stringify([accountScope, activeSource, routeIdentity(v)]))
      );
      for (const id of scrollMemory.current.keys()) {
        if (!historyKeys.has(id) && !recent.current.includes(id)) scrollMemory.current.delete(id);
      }
    }
    if (cached) return;
    let live = true;
    const requests = pending.current;
    let task = requests.get(dataKey);
    if (!task) {
      task = loadPage(route, activeSource);
      requests.set(dataKey, task);
      task.then(result => {
        if (requests.get(dataKey) !== task) return;
        const keep = recent.current;
        if (!result.home && !keep.includes(dataKey)) return;
        setPages(prev => {
          const next = new Map(prev).set(dataKey, result);
          // Pin the two home pages, cap retained lists to avoid unbounded cache growth.
          for (const [k, value] of next) {
            if (!value.home && !keep.includes(k)) next.delete(k);
          }
          return next;
        });
      }, () => {}).finally(() => {
        if (requests.get(dataKey) === task) requests.delete(dataKey);
      });
    }
    task.catch(err => {
      if (live) setFailed({key: dataKey, message: err?.message || '页面加载失败'});
    });
    return () => { live = false; };
  }, [route, activeSource, accountScope, dataKey, history, ready, retry, cached]);

  const handlePlayTrack = useCallback(async (track: TrackItem, queue?: TrackItem[], force = false, likedPlaylistId = 0, queueSource?: string) => {
    const clientPlayId = ++nextPlayId.current;
    pendingPlayId.current = clientPlayId;
    // Commit the row before WebView serializes a new playlist.
    flushSync(() => setPlayer(prev => ({...prev, track, clientPlayId, isLoading: true,
      positionMs: 0, durationMs: track.durationMs, chorus: null,
      queueSource: queueSource || prev.queueSource,
      canUseHeartbeat: track.source !== 'Local' && !track.cloudSongId &&
        (queue ? likedPlaylistId !== 0 : prev.canUseHeartbeat),
    })));
    const reuse = queue && !force && queue === sentQueue.current?.deref();
    if (queue && !reuse) sentQueue.current = new WeakRef(queue);
    try {
      await rpc('player.playTrack', {track, queue: reuse ? null : queue, likedPlaylistId, clientPlayId, queueSource: queueSource || ''});
    } catch (err: any) {
      if (nextPlayId.current !== clientPlayId) return;
      pendingPlayId.current = 0;
      setPlayer(prev => prev.clientPlayId === clientPlayId && prev.isLoading
        ? {...prev, isLoading: false, isPlaying: false} : prev);
      if (sentQueue.current?.deref() === queue) sentQueue.current = null;
      showToast(err?.message || '播放失败');
    }
  }, [showToast]);

  const handleToggleLike = useCallback(
    async (track?: TrackItem | null) => {
      const target = track;
      if (!target || target.source === 'Local') return;
      try {
        const res = await rpc<{ ok: boolean; isLiked: boolean }>('player.toggleLike', { track: target });
        if (res.ok) {
          showToast(res.isLiked ? `已喜欢《${target.name}》` : `已取消喜欢《${target.name}》`);
          setPages(prev => {
            const next = new Map(prev);
            const update = (tracks: TrackItem[]) => tracks.map(t =>
              t.source === target.source && t.id === target.id && t.externalId === target.externalId
                ? {...t, isLiked: res.isLiked} : t);
            for (const [k, entry] of prev) {
              if (entry.list) {
                const tracks = update(entry.list.tracks);
                if (entry.list.isLikedPlaylist && entry.list.playlistSource === target.source) {
                  const others = tracks.filter(t => t.id !== target.id || t.externalId !== target.externalId);
                  if (res.isLiked) others.unshift({...target, isLiked: true});
                  next.set(k, {list: {...entry.list, tracks: others}});
                } else next.set(k, {list: {...entry.list, tracks}});
              }
              if (entry.search) next.set(k, {search: {...entry.search, tracks: update(entry.search.tracks)}});
              if (entry.artist) next.set(k, {artist: {...entry.artist, tracks: update(entry.artist.tracks)}});
            }
            return next;
          });
        }
      } catch (err: any) {
        showToast(err?.message || '操作失败');
      }
    },
    [showToast]
  );

  const handleAddToPlaylist = useCallback(
    async (pl: PlaylistItem, track: TrackItem) => {
      try {
        const res = await rpc<{ ok: boolean; alreadyExists: boolean }>('playlist.addTrack', {
          source: pl.source,
          playlistId: pl.id,
          externalKind: pl.externalKind,
          trackId: track.id,
        });
        if (res.alreadyExists) showToast(`《${track.name}》已在「${pl.name}」中`);
        else if (res.ok) {
          setPages(prev => {
            const next = new Map(prev);
            for (const [k, {list}] of prev) {
              if (list && list.playlistSource === pl.source && list.playlistId === pl.id &&
                  list.playlistExternalKind === pl.externalKind &&
                  !list.tracks.some(t => t.id === track.id && t.externalId === track.externalId))
                next.set(k, {list: {...list, tracks: [track, ...list.tracks]}});
            }
            return next;
          });
          showToast(`已收藏到「${pl.name}」`);
        }
        else showToast('收藏到歌单失败');
      } catch (err: any) {
        showToast(err?.message || '收藏失败');
      }
    },
    [showToast]
  );

  const handleRemoveTrack = useCallback(
    async (track: TrackItem) => {
      if (route.kind === 'local') {
        const res = await rpc<{ ok: boolean; tracks: TrackItem[] }>('local.removeTrack', { path: track.externalId });
        if (res.ok) {
          setTrackPageData((cur) => (cur ? { ...cur, tracks: res.tracks } : cur));
          showToast(`已从本地曲库移除《${track.name}》`);
        }
        return;
      }
      if (visibleTrackPage?.playlistId) {
        const res = await rpc<{ ok: boolean }>('playlist.removeTrack', {
          source: visibleTrackPage.playlistSource || activeSource,
          playlistId: visibleTrackPage.playlistId,
          externalKind: visibleTrackPage.playlistExternalKind || 0,
          trackId: track.id,
        });
        if (res.ok) {
          setTrackPageData((cur) =>
            cur
              ? {
                  ...cur,
                  tracks: cur.tracks.filter(
                    (t) => !(t.source === track.source && t.id === track.id && t.externalId === track.externalId)
                  ),
                }
              : cur
          );
          showToast(`已从歌单移除《${track.name}》`);
        } else {
          showToast('移除歌曲失败');
        }
      }
    },
    [route.kind, visibleTrackPage, activeSource, showToast, setTrackPageData]
  );

  const handleOpenArtistFromTrack = useCallback(
    (artist: TrackArtist) => {
      if (artist.source !== 'Local') navigate({kind: 'artist', ...artist});
    },
    [navigate]
  );

  const handleOpenAlbumFromTrack = useCallback(
    (track: TrackItem) => {
      if (track.source === 'Local') return;
      if (!track.albumId && !track.externalAlbumId) return;
      navigate({
        kind: 'album',
        album: {
          id: track.albumId,
          externalId: track.externalAlbumId,
          source: track.source,
          name: track.album,
          artistName: track.artists,
          coverUrl: track.coverUrl,
          size: 0,
          yearText: '',
        },
      });
    },
    [navigate]
  );

  const queueLoading = useRef(false);
  const queueVersion = JSON.stringify([player.playMode, player.queueSource]);
  const loadedQueueVersion = useRef('');
  const handleOpenQueue = useCallback(async () => {
    if (queueLoading.current) return;
    queueLoading.current = true;
    try {
      const q = await rpc<TrackItem[]>('player.getQueue');
      loadedQueueVersion.current = queueVersion;
      setQueueTracks(q || []);
    } catch {
      loadedQueueVersion.current = '';
    } finally {
      queueLoading.current = false;
      setQueueOpen(true);
    }
  }, [queueVersion]);

  useEffect(() => {
    if (!queueOpen) {
      // 退出动画结束后释放队列副本，快速重开时保留新数据。
      const timer = window.setTimeout(() => {
        if (!queueLoading.current) setQueueTracks(prev => prev.length ? [] : prev);
      }, 350);
      return () => clearTimeout(timer);
    }
    if (loadedQueueVersion.current === queueVersion) return;
    let alive = true;
    rpc<TrackItem[]>('player.getQueue').then(q => {
      if (!alive) return;
      loadedQueueVersion.current = queueVersion;
      setQueueTracks(q || []);
    }).catch(() => {});
    return () => { alive = false; };
  }, [queueOpen, queueVersion]);

  const handleUpdateSettings = useCallback(async (patch: Partial<AppSettingsDto>) => {
    setSettings((prev) => ({ ...prev, ...patch }));
    try {
      const updated = await rpc<AppSettingsDto>('settings.update', patch as any);
      setSettings(updated);
    } catch {}
  }, []);

  const handleSwitchSource = useCallback(
    async (source: 'Netease' | 'QQ') => {
      try {
        sentQueue.current = null;
        await rpc('account.switchSource', { source });
        showToast(`已切换到${source === 'QQ' ? ' QQ 音乐' : '网易云音乐'}`);
        setNavDirection('forward');
        setHistory([{ kind: 'discover' }]);
      } catch (err: any) {
        showToast(err?.message || '切换平台失败');
      }
    },
    [showToast]
  );

  const handleStartRoam = useCallback(async () => {
    try {
      sentQueue.current = null;
      await rpc('roam.start');
      setLyricsOpen(true);
    } catch (err: any) {
      showToast(err?.message || '开启漫游失败');
    }
  }, [showToast]);

  const handleAddLocalFolder = useCallback(async () => {
    const res = await rpc<{ cancelled: boolean; added: number; tracks: TrackItem[] }>('local.addFolder');
    if (!res.cancelled) {
      setTrackPageData((cur) =>
        cur ? { ...cur, tracks: res.tracks, subtitle: `本地开放音频曲库 · 共 ${res.tracks.length} 首` } : cur
      );
      showToast(res.added > 0 ? `成功导入 ${res.added} 首本地歌曲` : '未发现新增音频文件');
    }
  }, [showToast, setTrackPageData]);

  const likedPlaylistId = route.kind !== 'playlist' || !visibleTrackPage?.isLikedPlaylist ? 0
    : visibleTrackPage.playlistSource === 'QQ' ? -1 : Math.max(0, visibleTrackPage.playlistId || 0);
  const activeQueueSource = useMemo(() => {
    if (route.kind === 'daily') return '每日推荐';
    if (route.kind === 'cloud') return '音乐云盘';
    if (route.kind === 'local') return '本地音乐';
    if (!visibleTrackPage) return '';
    if (route.kind === 'album') return `专辑 · ${visibleTrackPage.title}`;
    if (visibleTrackPage.isLikedPlaylist) return '我喜欢的音乐';
    return `歌单 · ${visibleTrackPage.title}`;
  }, [route.kind, visibleTrackPage]);
  const playListTrack = useCallback((track: TrackItem, queue: TrackItem[], force = false) =>
    handlePlayTrack(track, queue, force, likedPlaylistId, activeQueueSource), [handlePlayTrack, likedPlaylistId, activeQueueSource]);

  const handleStartHeartbeat = useCallback(async (origin = 0) => {
    try {
      sentQueue.current = null;
      await rpc('player.startHeartbeat', {likedPlaylistId: origin});
    } catch (err: any) {
      showToast(err?.message || '开启心动模式失败');
    }
  }, [showToast]);

  const handleCyclePlayMode = useCallback(() => {
    const next = player.playMode === 3 ? 0 : (player.playMode + 1) % (player.canUseHeartbeat ? 4 : 3);
    if (next === 3) {
      handleStartHeartbeat();
    } else {
      send('player.setPlayMode', { mode: next });
    }
  }, [player.playMode, player.canUseHeartbeat, handleStartHeartbeat]);

  const filteredVisibleTracks = useMemo(() => {
    if (!visibleTrackPage) return [];
    const kw = playlistFilter.trim().toLowerCase();
    if (!kw) return visibleTrackPage.tracks;
    return visibleTrackPage.tracks.filter(
      (t) =>
        t.name.toLowerCase().includes(kw) ||
        t.artists.toLowerCase().includes(kw) ||
        (t.album && t.album.toLowerCase().includes(kw))
    );
  }, [visibleTrackPage, playlistFilter]);

  const currentIndex = useMemo(() => {
    const cur = player.track;
    return cur ? filteredVisibleTracks.findIndex(t => t.source === cur.source &&
      t.id === cur.id && (t.externalId || '') === (cur.externalId || '')) : -1;
  }, [player.track, filteredVisibleTracks]);
  const isCurrentTrackInVisibleList = currentIndex >= 0;

  const handleLocateCurrentTrack = useCallback(() => {
    const viewport = scrollRef.current;
    const table = viewport?.querySelector<HTMLElement>('[data-track-list]');
    if (!viewport || !table || currentIndex < 0) return;
    const top = table.getBoundingClientRect().top - viewport.getBoundingClientRect().top + viewport.scrollTop;
    viewport.scrollTo({top: top + (currentIndex + .5) * 54 - viewport.clientHeight / 2, behavior: 'smooth'});
  }, [currentIndex]);

  const curNickname = useMemo(() => {
    const a = activeSource === 'QQ' ? accounts.qq : accounts.netease;
    return a.isLoggedIn ? a.nickname : '';
  }, [activeSource, accounts]);

  async function changeBatch() {
    if (!discoverData || changingBatch) return;
    setChangingBatch(true);
    const offset = ((discoverData.offset ?? 0) + 12) % 120;
    try {
      const featured = await rpc<PlaylistItem[]>('discover.featured', {source: activeSource, offset});
      if (!featured.length) return showToast('暂无更多歌单');
      patchPage(p => p.home === discoverData ? {home: {...discoverData, featured, offset}} : p);
      homeShelves.current[activeSource + '精选好歌单']?.scrollTo({left: 0});
    } catch { showToast('歌单加载失败'); }
    finally { setChangingBatch(false); }
  }

  const hasInstantTrackShell = !visibleTrackPage && (route.kind === 'playlist' || route.kind === 'album');
  const displayTrackPage: TrackPage | undefined = visibleTrackPage ?? (
    route.kind === 'playlist'
      ? {
          title: route.playlist.name,
          subtitle: `${route.playlist.creatorName || '歌单'}${route.playlist.trackCount > 0 ? ` · ${route.playlist.trackCount} 首歌曲` : ''}`,
          description: route.playlist.description,
          coverUrl: route.playlist.coverUrl,
          tracks: [],
          playlistId: route.playlist.id,
          playlistExternalKind: route.playlist.externalKind,
          playlistSource: route.playlist.source,
          isLikedPlaylist: Boolean(
            route.playlist.isLikedPlaylist || (route.playlist.source === 'QQ' && route.playlist.isMine && route.playlist.externalKind === 201)
          ),
        }
      : route.kind === 'album'
        ? {
            title: route.album.name,
            subtitle: `专辑 · ${route.album.artistName}${route.album.size > 0 ? ` · ${route.album.size} 首` : ''}`,
            coverUrl: route.album.coverUrl,
            tracks: [],
            albumId: route.album.id,
            albumSource: route.album.source,
            albumArtistName: route.album.artistName,
          }
        : undefined
  );

  return (
    <div data-glass={glassMode}
      style={{
        '--glass-alpha': glassAlpha,
        '--accent': settings.themePreset === 'Dynamic' ? player.accentColor || '#FA2D48' : undefined,
      } as React.CSSProperties}
      className="h-screen w-screen overflow-hidden bg-[var(--bg-canvas)] text-[var(--text-primary)] relative">
      <div className="underlay" data-covered={lyricsOpen && covered && !audioOpen && !queueOpen && !settingsOpen && !collectTrack}>
      {/* Zero-flash GPU ambient color bleed on home when Glass + CoverAmbientOnHome are enabled */}
      {((glassEnabled && settings.coverAmbientOnHome) || settings.themePreset === 'Dynamic') && (
        <div
          className="fixed inset-0 pointer-events-none z-0 overflow-hidden"
          style={{ opacity: (settings.isDark ? 0.24 : 0.045) * glassAlpha }}
        >
          <HomeAura top={player.editorialColor || '#242429'} bottom={player.accentColor || '#FA2D48'} />
        </div>
      )}
      {/* Sidebar Drawer */}
      <Sidebar
        expanded={sidebarOpen}
        searchRequest={searchRequest}
        onToggleExpanded={(next) => {
          if (sidebarGuideOpen) dismissSidebarGuide();
          setSidebarOpen((v) => (next !== undefined ? next : !v));
        }}
        route={route}
        canGoBack={history.length > 1}
        onGoBack={goBack}
        onNavigate={navigate}
        onStartRoam={handleStartRoam}
        onSearchSubmit={(kw) => navigate({ kind: 'search', keyword: kw, source: activeSource === 'QQ' ? 'QQ' : 'Netease' })}
        onPlaySingleTrack={(t) => handlePlayTrack(t, [t], false, 0, '搜索单曲')}
        activeSource={activeSource}
        accounts={accounts}
        playlists={playlists}
        collectedAlbums={collectedAlbums}
        glassEnabled={glassEnabled}
        onSwitchSource={handleSwitchSource}
        onOpenSettings={(tab = 'appearance') => {
          setSettingsTab(tab);
          setSettingsOpen(true);
        }}
      />

      {/* Right Main Column (offset by fixed 68px collapsed rail so drawer never shifts layout!) */}
      <div className="h-full pl-[68px] flex flex-col relative">
        {/* Frameless Draggable Titlebar */}
        <header
          onMouseDown={startTitleDrag}
          onDoubleClick={(e) => {
            if ((e.target as HTMLElement).closest('button')) return;
            send('window.toggleMaximize');
          }}
          className="h-12 px-6 flex items-center justify-between shrink-0 z-10"
        >
          <div className="flex items-center gap-2">
            {history.length > 1 && (
              <button
                onClick={goBack}
                title="返回"
                className="w-8 h-8 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] flex items-center justify-center transition-colors cursor-pointer"
              >
                <ArrowLeft className="w-4 h-4" />
              </button>
            )}
          </div>

          <div className="flex items-center gap-1">
            <TrialBadge />
            <button
              onClick={() => {
                setSettingsTab('appearance');
                setSettingsOpen(true);
              }}
              title="设置"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Settings className="w-4 h-4" strokeWidth={1.8} />
            </button>
            <button
              onClick={() => send('window.minimize')}
              title="最小化"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Minus className="w-4 h-4" />
            </button>
            <button
              onClick={() => send('window.toggleMaximize')}
              title="最大化 / 还原"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[var(--bg-hover)] text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer"
            >
              <Square className="w-3.5 h-3.5" />
            </button>
            <button
              onClick={() => send('window.close')}
              title="最小化到托盘"
              className="w-8 h-8 rounded-lg flex items-center justify-center hover:bg-[#FA2D48] hover:text-white text-[var(--text-secondary)] transition-colors cursor-pointer"
            >
              <X className="w-4 h-4" />
            </button>
          </div>
        </header>

        {route.kind === 'search' && (
          <nav aria-label="搜索平台" className="flex gap-1 pl-9 pb-2">
            {(['Netease', 'QQ'] as const).map(source => (
              <button key={source} aria-pressed={source === route.source}
                className="px-4 py-1.5 rounded-full text-sm aria-pressed:bg-[var(--accent)] aria-pressed:text-white hover:bg-black/5"
                onClick={() => {
                  if (route.source === source && failed?.key === dataKey) setRetry(n => n + 1);
                  else setHistory(stack => switchSearch(stack, source));
                }}>
                {source === 'QQ' ? 'QQ 音乐' : '网易云音乐'}
              </button>
            ))}
          </nav>
        )}
        {/* Scrollable Page Viewport */}
        <main className="relative isolate flex-1 min-h-0" data-solid={!glassEnabled && settings.themePreset !== "Dynamic"}>
          {[...Array.from(pages).filter(([id, data]) => data.home && id !== key).map(([id]) => id), key].map(id => (
            <PageScene key={id} active={id === key}
              loaded={id === key ? (pages.has(dataKey) || hasInstantTrackShell) : pages.has(id)}
              direction={navDirection}
              skeletonKind={
                id !== key ? 'home'
                  : route.kind === 'artist' ? 'artist'
                  : (route.kind === 'artist_albums' || (route.kind === 'search_more' && route.section !== 'tracks')) ? 'albums'
                  : (route.kind === 'playlist' || route.kind === 'album' || route.kind === 'daily' || route.kind === 'local' || route.kind === 'cloud' || route.kind === 'artist_tracks' || (route.kind === 'search_more' && route.section === 'tracks')) ? 'detail'
                  : 'home'
              }
              scrollRef={scrollRef}
              memory={pages.get(id)?.home ? undefined : scrollMemory.current} pageId={id}
              error={id === key && failed?.key === dataKey ? failed.message : undefined} retry={() => setRetry(n => n + 1)}>
              {id === key && (page || hasInstantTrackShell) && <>
                {discoverData && <div className="discover-home mx-auto max-w-[1320px] pb-[116px] pl-2 space-y-6">
                  <div className="mb-4">
                        <h1 className="page-title">
                          {getGreeting()}
                          {curNickname ? `，${curNickname}` : ''}
                        </h1>
                        <p className="text-[12px] text-[var(--text-secondary)] mt-0.5">
                          {getDateLabel()} · {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'}
                        </p>
                      </div>

                      {/* Featured Hero Row */}
                      <section>
                    <div className="flex items-center justify-between mb-2.5">
                      <h2 className="section-title">为你精选</h2>
                      <button onClick={() => navigate({ kind: 'stats' })} className="flex items-center gap-1.5 text-[12px] font-medium px-3 py-1 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer">
                        <BarChart3 size={14} />听歌统计
                      </button>
                    </div>
                    <div className="hero-grid">
                          {/* Daily Recommend Editorial Poster Card */}
                          <div
                            onClick={() => navigate({ kind: 'daily' })}
                            className="group hero-card hero-card-daily"
                          >
                            {discoverData?.dailyPreview?.[0]?.coverUrl && (
                              <img
                                src={resizeCoverUrl(discoverData.dailyPreview[0].coverUrl, 360)}
                                alt=""
                                className="absolute inset-0 w-full h-full object-cover scale-[1.03] group-hover:scale-[1.08] transition-transform duration-700 ease-out"
                              />
                            )}
                            <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(10,11,16,0.22)_0%,rgba(10,11,16,0.16)_36%,rgba(10,11,16,0.74)_74%,rgba(10,11,16,0.92)_100%)]" />
                            <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                              <span className="hero-pill tnum">每日 6:00 更新</span>
                              <div className="flex items-end justify-between gap-3">
                                <div className="min-w-0">
                                  <div className="text-[22px] font-bold tracking-tight leading-tight">每日推荐</div>
                                  <div className="text-[12px] text-white/82 truncate mt-1">
                                    {discoverData?.dailyPreview?.[0]
                                      ? `${discoverData.dailyPreview[0].name} · ${discoverData.dailyPreview[0].artists}`
                                      : '登录查看今日专属推荐'}
                                  </div>
                                  <div className="text-[11px] text-white/58 mt-0.5">根据你的音乐口味每日定制</div>
                                </div>
                                <div className="hero-play-fab shrink-0">
                                  <Play className="w-4 h-4 fill-current ml-0.5" />
                                </div>
                              </div>
                            </div>
                          </div>

                          {/* Personal Roam Editorial Poster Card */}
                          {(() => {
                            const roamCover =
                              discoverData?.dailyPreview?.[1]?.coverUrl ||
                              discoverData?.recommendPlaylists?.[0]?.coverUrl ||
                              player.track?.coverUrl ||
                              discoverData?.dailyPreview?.[0]?.coverUrl;
                            return (
                              <div
                                onClick={handleStartRoam}
                                className="group hero-card hero-card-roam"
                              >
                                {roamCover && (
                                  <img
                                    src={resizeCoverUrl(roamCover, 360)}
                                    alt=""
                                    className="absolute inset-0 w-full h-full object-cover blur-[26px] scale-[1.28] saturate-[1.35] brightness-[0.62] group-hover:brightness-[0.72] transition-all duration-700 ease-out"
                                  />
                                )}
                                <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(14,16,26,0.24)_0%,rgba(12,14,22,0.44)_48%,rgba(10,11,18,0.88)_100%)]" />
                                {/* Minimal translucent acoustic wave watermark */}
                                <svg
                                  viewBox="0 0 120 120"
                                  fill="none"
                                  className="pointer-events-none absolute -top-3 -right-3 w-[124px] h-[124px] text-white opacity-[0.14] group-hover:opacity-[0.22] group-hover:scale-105 transition-all duration-500"
                                >
                                  <circle cx="84" cy="36" r="18" stroke="currentColor" strokeWidth="1.4" />
                                  <circle cx="84" cy="36" r="34" stroke="currentColor" strokeWidth="1.2" opacity="0.72" />
                                  <circle cx="84" cy="36" r="50" stroke="currentColor" strokeWidth="1" opacity="0.45" />
                                  <path
                                    d="M68 36v0M76 29v14M84 23v26M92 29v14M100 36v0"
                                    stroke="currentColor"
                                    strokeWidth="3.2"
                                    strokeLinecap="round"
                                    opacity="0.88"
                                  />
                                </svg>
                                <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                                  <span className="hero-pill">
                                    <InfinityIcon className="w-3 h-3" />
                                    无限电台
                                  </span>
                                  <div className="flex items-end justify-between gap-3">
                                    <div className="min-w-0">
                                      <div className="text-[20px] font-bold tracking-tight leading-tight">私人漫游</div>
                                      <div className="text-[11.5px] text-white/74 truncate mt-1">
                                        直达沉浸歌词，无限发现好歌
                                      </div>
                                    </div>
                                    <div className="hero-play-fab shrink-0">
                                      <Play className="w-4 h-4 fill-current ml-0.5" />
                                    </div>
                                  </div>
                                </div>
                              </div>
                            );
                          })()}

                          {/* Liked Music Editorial Poster Card */}
                          {(() => {
                            const likedCover = likedPlaylist?.coverUrl || discoverData?.dailyPreview?.[2]?.coverUrl;
                            return (
                              <div
                                onClick={() =>
                                  likedPlaylist
                                    ? navigate({ kind: 'playlist', playlist: likedPlaylist })
                                    : showToast('请先登录账号')
                                }
                                className="group hero-card hero-card-liked"
                              >
                                {likedCover && (
                                  <img
                                    src={resizeCoverUrl(likedCover, 360)}
                                    alt=""
                                    className="absolute inset-0 w-full h-full object-cover blur-[26px] scale-[1.28] saturate-[1.3] brightness-[0.58] group-hover:brightness-[0.68] transition-all duration-700 ease-out"
                                  />
                                )}
                                <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(26,11,17,0.22)_0%,rgba(20,10,15,0.44)_48%,rgba(14,9,12,0.88)_100%)]" />
                                {/* Floating miniature cover card with heart badge */}
                                <div className="pointer-events-none absolute top-4 right-4 z-10">
                                  {likedPlaylist?.coverUrl ? (
                                    <div className="relative w-[56px] h-[56px] rounded-[11px] rotate-[4deg] group-hover:rotate-[1deg] group-hover:scale-[1.06] transition-transform duration-500 shadow-[0_12px_26px_rgba(0,0,0,0.46)] ring-1 ring-white/20 overflow-visible">
                                      <img
                                        src={resizeCoverUrl(likedPlaylist.coverUrl, 120)}
                                        alt=""
                                        className="w-full h-full rounded-[11px] object-cover"
                                      />
                                      <span className="absolute -bottom-1.5 -right-1.5 w-5 h-5 rounded-full bg-[#FA2D48] text-white shadow-md flex items-center justify-center ring-2 ring-[#1c1016]/85">
                                        <Heart className="w-2.5 h-2.5 fill-current" />
                                      </span>
                                    </div>
                                  ) : (
                                    <div className="w-[52px] h-[52px] rounded-[12px] bg-white/10 backdrop-blur-md ring-1 ring-white/16 flex items-center justify-center">
                                      <Heart className="w-5 h-5 text-[#FA2D48] fill-[#FA2D48]" />
                                    </div>
                                  )}
                                </div>
                                <div className="relative z-10 h-full p-5 flex flex-col justify-between">
                                  <span className="hero-pill tnum">
                                    <Heart className="w-3 h-3 text-[#FA2D48] fill-[#FA2D48]" />
                                    {likedPlaylist && likedPlaylist.trackCount > 0
                                      ? `喜欢 · ${likedPlaylist.trackCount} 首`
                                      : '红心收藏'}
                                  </span>
                                  <div className="flex items-end justify-between gap-3">
                                    <div className="min-w-0">
                                      <div className="text-[20px] font-bold tracking-tight leading-tight">我喜欢的音乐</div>
                                      <div className="text-[11.5px] text-white/74 truncate mt-1">
                                        红心歌单 · 支持心动模式
                                      </div>
                                    </div>
                                    <div className="hero-play-fab shrink-0">
                                      <Play className="w-4 h-4 fill-current ml-0.5" />
                                    </div>
                                  </div>
                                </div>
                              </div>
                            );
                          })()}
                        </div>
                      </section>

                  {discoverData && [
                    { title: '今日为你推荐', items: discoverData.recommendPlaylists },
                    { title: '精选好歌单', items: discoverData.featured ?? [] },
                    { title: '官方排行榜', items: discoverData.charts ?? [] },
                  ].map(({title, items}) => items.length > 0 && (
                        <section key={title}>
                      <div className="flex items-center gap-2 mb-2.5">
                        <h2 className="section-title mr-auto">{title}</h2>
                        {title === '精选好歌单' && (
                          <button className="text-[11.5px] px-2 py-1 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer" disabled={changingBatch} onClick={changeBatch}>换一批</button>
                        )}
                        {[-1, 1].map(dir => (
                          <button key={dir} aria-label={dir < 0 ? '上一组' : '下一组'}
                            className="size-6 rounded-full hover:bg-[var(--bg-hover)] cursor-pointer"
                            onClick={() => homeShelves.current[activeSource + title]?.scrollBy({left: dir * 460, behavior: 'smooth'})}>
                            {dir < 0 ? '‹' : '›'}
                          </button>
                        ))}
                      </div>
                      <div ref={el => { homeShelves.current[activeSource + title] = el; }} className="flex gap-4 overflow-x-auto pb-1 [scrollbar-width:none]">
                        {title === '官方排行榜'
                          ? items.map((pl, idx) => {
                              const tone = CHART_EDITORIAL_PALETTE[idx % CHART_EDITORIAL_PALETTE.length];
                              return (
                                <div
                                  key={`rec-${pl.source}-${pl.id}-${pl.externalId}`}
                                  onClick={() => navigate({ kind: 'playlist', playlist: pl })}
                                  style={{ width: 214, background: tone.bg }}
                                  className="group chart-editorial-card aspect-[16/10] shrink-0 cursor-pointer select-none"
                                >
                                  {/* Crisp bespoke vector editorial motif (avoids garish source banners & duplicate cover text) */}
                                  <svg
                                    viewBox="0 0 220 138"
                                    fill="none"
                                    aria-hidden="true"
                                    className="pointer-events-none absolute inset-0 w-full h-full opacity-[0.22] group-hover:opacity-[0.30] group-hover:scale-[1.04] transition-all duration-500 ease-out"
                                  >
                                    {idx % 3 === 0 ? (
                                      <>
                                        <circle cx="176" cy="36" r="24" stroke="white" strokeWidth="1.6" opacity="0.9" />
                                        <circle cx="176" cy="36" r="46" stroke="white" strokeWidth="1.3" opacity="0.6" />
                                        <circle cx="176" cy="36" r="70" stroke="white" strokeWidth="1.1" opacity="0.35" />
                                        <circle cx="176" cy="36" r="96" stroke="white" strokeWidth="1" opacity="0.18" />
                                      </>
                                    ) : idx % 3 === 1 ? (
                                      <>
                                        <path d="M-10 98 Q 65 44, 140 72 T 236 32" stroke="white" strokeWidth="22" strokeLinecap="round" opacity="0.22" />
                                        <path d="M-10 122 Q 78 68, 154 94 T 236 58" stroke="white" strokeWidth="14" strokeLinecap="round" opacity="0.16" />
                                        <circle cx="188" cy="24" r="44" fill="white" opacity="0.12" />
                                      </>
                                    ) : (
                                      <>
                                        <rect x="128" y="-12" width="38" height="38" rx="9" fill="white" opacity="0.20" />
                                        <rect x="174" y="-12" width="38" height="38" rx="9" fill="white" opacity="0.14" />
                                        <rect x="128" y="34" width="38" height="38" rx="9" fill="white" opacity="0.14" />
                                        <rect x="174" y="34" width="38" height="38" rx="9" fill="white" opacity="0.24" />
                                        <rect x="174" y="80" width="38" height="38" rx="9" fill="white" opacity="0.12" />
                                      </>
                                    )}
                                  </svg>
                                  {/* Subtle editorial top-light & bottom readability scrim */}
                                  <div className="absolute inset-0 bg-[linear-gradient(180deg,rgba(255,255,255,0.10)_0%,rgba(0,0,0,0.00)_44%,rgba(0,0,0,0.28)_100%)]" />
                                  <div className="relative z-10 h-full p-3.5 flex flex-col justify-between">
                                    <div className="flex items-center justify-between gap-2">
                                      <span className="text-[10px] font-bold tracking-[0.08em] uppercase text-white/75">
                                        TOP CHART
                                      </span>
                                      {pl.playCountText && (
                                        <span className="px-2 py-0.5 rounded-full text-[10.5px] tnum font-semibold bg-black/24 text-white/95 backdrop-blur-md inline-flex items-center gap-1">
                                          <HeadphoneGlyph className="w-[10.5px] h-[10.5px] shrink-0 opacity-95" />
                                          <span>{pl.playCountText}</span>
                                        </span>
                                      )}
                                    </div>
                                    <div className="flex items-end justify-between gap-2">
                                      <div className="min-w-0">
                                        <div className="text-[15.5px] font-bold tracking-tight text-white leading-snug line-clamp-2 drop-shadow-[0_1px_2px_rgba(0,0,0,0.22)]">
                                          {pl.name}
                                        </div>
                                      </div>
                                      <div className="w-8 h-8 rounded-full bg-white/22 hover:bg-white/32 backdrop-blur-md border border-white/25 text-white shadow-lg flex items-center justify-center shrink-0 opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                                        <Play className="w-3.5 h-3.5 fill-current ml-0.5" />
                                      </div>
                                    </div>
                                  </div>
                                </div>
                              );
                            })
                          : items.map((pl) => (
                              <div
                                key={`rec-${pl.source}-${pl.id}-${pl.externalId}`}
                                onClick={() => navigate({ kind: 'playlist', playlist: pl })}
                                className="group shelf-card-lift cursor-pointer shrink-0"
                                style={{ width: 174 }}
                              >
                                <div className="aspect-square rounded-[10px] overflow-hidden bg-[var(--bg-surface)] cover-frame">
                                  <img
                                    src={resizeCoverUrl(pl.coverUrl, 360)}
                                    alt=""
                                    loading={title === '今日为你推荐' ? 'eager' : 'lazy'}
                                    decoding="async"
                                    className="w-full h-full object-cover group-hover:scale-105 transition-transform duration-500"
                                  />
                                  {pl.playCountText && (
                                    <span className="absolute top-2 right-2 px-2 py-0.5 rounded-full caption tnum font-semibold bg-black/55 text-white backdrop-blur-md inline-flex items-center gap-1">
                                      <HeadphoneGlyph className="w-[11px] h-[11px] shrink-0 opacity-95" />
                                      <span>{pl.playCountText}</span>
                                    </span>
                                  )}
                                  <div className="absolute right-2.5 bottom-2.5 w-9 h-9 rounded-full bg-[var(--accent)] text-white shadow-lg flex items-center justify-center opacity-0 translate-y-1 group-hover:opacity-100 group-hover:translate-y-0 transition-all duration-200">
                                    <Play className="w-4 h-4 fill-current ml-0.5" />
                                  </div>
                                </div>
                                <div className="mt-2 song-title line-clamp-2 leading-snug text-[var(--text-primary)]">
                                  {pl.name}
                                </div>
                              </div>
                            ))}
                      </div>
                        </section>
                  ))}

                      {/* New Songs */}
                      {discoverData && discoverData.newSongs.length > 0 && (
                        <section>
                      <h2 className="section-title mb-2.5">新歌速递</h2>
                          <div className="grid grid-cols-1 md:grid-cols-2 gap-2">
                            {discoverData.newSongs.map((t, idx) => (
                              <div
                                key={`ns-${t.id}-${idx}`}
                                onClick={() => handlePlayTrack(t, discoverData.newSongs, false, 0, '新歌速递')}
                                className="group p-2 rounded-xl flex items-center gap-3 hover:bg-[var(--bg-hover)] transition-colors cursor-pointer"
                              >
                                <img
                                  src={resizeCoverUrl(t.thumbCoverUrl || t.coverUrl, 120)}
                                  alt=""
                                  className="w-11 h-11 cover-thumb object-cover shrink-0 bg-[var(--bg-surface)]"
                                />
                                <div className="min-w-0 flex-1">
                                  <div className="song-title truncate">{t.name}</div>
                                  <div className="song-meta truncate">
                                    <ArtistLinks track={t} onOpenArtist={handleOpenArtistFromTrack} />
                                  </div>
                                </div>
                                <span className="caption text-[var(--text-muted)] tnum pr-1">{t.durationText}</span>
                              </div>
                            ))}
                          </div>
                        </section>
                      )}
                </div>}
                <div className="max-w-[1320px] mx-auto">

                  {/* ── TRACK LIST PAGES (Daily / Playlist / Album / Cloud / Local) ── */}
                  {displayTrackPage && (
                    <div>
                            {/* Header */}
                            <div className="flex items-end gap-6 mb-7">
                              <div className="w-[192px] h-[192px] rounded-[13px] overflow-hidden shrink-0 bg-[var(--bg-surface)] shadow-xl cover-frame">
                                {displayTrackPage.coverUrl ? (
                                  <img src={resizeCoverUrl(displayTrackPage.coverUrl, 360)} alt="" className="w-full h-full object-cover" />
                                ) : (
                                  <div className="w-full h-full flex items-center justify-center text-[var(--text-muted)]">
                                    <Music2 className="w-12 h-12" />
                                  </div>
                                )}
                              </div>

                              <div className="min-w-0 flex-1 pb-1">
                                <div className="caption font-semibold text-[var(--text-secondary)] mb-1">
                                  {route.kind === 'daily'
                                    ? '每日推荐'
                                    : route.kind === 'album'
                                      ? '专辑'
                                      : route.kind === 'cloud'
                                        ? '云盘'
                                        : route.kind === 'local'
                                          ? '本地曲库'
                                          : '歌单'}
                                </div>
                                <h1 className="page-title truncate">{displayTrackPage.title}</h1>
                                <p className="song-meta tnum mt-1">
                                  {route.kind === 'album' && displayTrackPage.albumArtistName ? (
                                    <>
                                      <span>专辑 · </span>
                                      <ArtistLinks
                                        artistText={displayTrackPage.albumArtistName}
                                        source={displayTrackPage.albumSource || activeSource}
                                        onOpenArtist={handleOpenArtistFromTrack}
                                      />
                                      {displayTrackPage.tracks.length > 0 && ` · ${displayTrackPage.tracks.length} 首`}
                                    </>
                                  ) : (
                                    displayTrackPage.subtitle
                                  )}
                                  {displayTrackPage.tracks.length > 0 && ` · ${formatTotalDuration(displayTrackPage.tracks)}`}
                                </p>
                                {displayTrackPage.description && (
                                  <p className="text-[12px] text-[var(--text-muted)] mt-1.5 line-clamp-2 max-w-[620px]">
                                    {displayTrackPage.description}
                                  </p>
                                )}

                                <div className="mt-4 flex flex-wrap items-center justify-between gap-3">
                                  <div className="flex flex-wrap items-center gap-2.5">
                                    <button
                                      onClick={() => {
                                        if (filteredVisibleTracks.length > 0)
                                          playListTrack(filteredVisibleTracks[0], filteredVisibleTracks);
                                      }}
                                      disabled={!visibleTrackPage || filteredVisibleTracks.length === 0}
                                      className="px-5 h-9 rounded-full bg-[var(--accent)] hover:opacity-90 disabled:opacity-50 text-white text-[13px] font-semibold flex items-center gap-1.5 shadow cursor-pointer transition-opacity"
                                    >
                                      <Play className="w-4 h-4 fill-current" /> 播放全部
                                    </button>
                                    <button
                                      onClick={() => {
                                        if (filteredVisibleTracks.length > 0) {
                                          const rnd =
                                            filteredVisibleTracks[Math.floor(Math.random() * filteredVisibleTracks.length)];
                                          send('player.setPlayMode', { mode: 2 });
                                          playListTrack(rnd, filteredVisibleTracks, true);
                                        }
                                      }}
                                      disabled={!visibleTrackPage || filteredVisibleTracks.length === 0}
                                      className="px-4 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] disabled:opacity-50 border border-[var(--border-subtle)] text-[13px] font-medium flex items-center gap-1.5 cursor-pointer"
                                    >
                                      <Shuffle className="w-3.5 h-3.5" /> 随机播放
                                    </button>
                                    {displayTrackPage.isLikedPlaylist && (
                                      <button
                                        onClick={() => handleStartHeartbeat(likedPlaylistId)}
                                        className="px-4 h-9 rounded-full bg-[var(--accent-soft)] hover:opacity-90 border border-[var(--accent)]/30 text-[var(--accent)] text-[13px] font-semibold flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <Activity className="w-3.5 h-3.5" /> 心动模式
                                      </button>
                                    )}
                                    {route.kind === 'album' && displayTrackPage.albumSource === 'Netease' && visibleTrackPage && (
                                      <button
                                        onClick={async () => {
                                          const next = !visibleTrackPage.isAlbumCollected;
                                          const res = await rpc<{ ok: boolean; isCollected: boolean }>('album.collect', {
                                            id: visibleTrackPage.albumId,
                                            source: visibleTrackPage.albumSource,
                                            collect: next,
                                          });
                                          if (res.ok) {
                                            setTrackPageData((cur) =>
                                              cur ? { ...cur, isAlbumCollected: res.isCollected } : cur
                                            );
                                            showToast(res.isCollected ? '已收藏该专辑' : '已取消收藏专辑');
                                          }
                                        }}
                                        className="px-4 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[13px] font-medium flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <Heart
                                          className={`w-3.5 h-3.5 ${
                                            visibleTrackPage.isAlbumCollected ? 'fill-[#FA2D48] text-[#FA2D48]' : ''
                                          }`}
                                        />
                                        {visibleTrackPage.isAlbumCollected ? '已收藏专辑' : '收藏专辑'}
                                      </button>
                                    )}
                                    {route.kind === 'local' && (
                                      <button
                                        onClick={handleAddLocalFolder}
                                        className="px-4 h-9 rounded-full bg-[var(--bg-surface)] hover:bg-[var(--bg-hover)] border border-[var(--border-subtle)] text-[13px] font-medium flex items-center gap-1.5 cursor-pointer"
                                      >
                                        <FolderPlus className="w-4 h-4" /> 添加文件夹
                                      </button>
                                    )}
                                  </div>

                                  {/* In-playlist instant filter box */}
                                  <div className="h-9 w-[210px] rounded-full bg-[var(--bg-surface)] border border-[var(--border-subtle)] px-3 flex items-center gap-2">
                                    <Search className="w-3.5 h-3.5 text-[var(--text-muted)] shrink-0" />
                                    <input
                                      value={playlistFilter}
                                      onChange={(e) => setPlaylistFilter(e.target.value)}
                                      placeholder="筛选歌单内歌曲..."
                                      className="w-full bg-transparent outline-none text-[12px] text-[var(--text-primary)] placeholder:text-[var(--text-muted)]"
                                    />
                                    {playlistFilter && (
                                      <button
                                        onClick={() => setPlaylistFilter('')}
                                        className="text-[var(--text-muted)] hover:text-[var(--text-primary)] cursor-pointer"
                                      >
                                        <X className="w-3.5 h-3.5" />
                                      </button>
                                    )}
                                  </div>
                                </div>
                              </div>
                            </div>

                            {visibleTrackPage ? (
                              <TrackTable
                                tracks={filteredVisibleTracks}
                                currentTrack={player.track}
                                isPlaying={player.isPlaying} isLoading={player.isLoading}
                                userPlaylists={playlists}
                                canRemove={visibleTrackPage.canRemove}
                                removeLabel={visibleTrackPage.removeLabel}
                                onPlay={playListTrack}
                                onInsertNext={insertNext}
                                onToggleLike={handleToggleLike}
                                onAddToPlaylist={handleAddToPlaylist}
                                onRemoveTrack={handleRemoveTrack}
                                onOpenArtist={handleOpenArtistFromTrack}
                                onOpenAlbum={handleOpenAlbumFromTrack}
                                onOpenLocalFolder={openLocalFolder}
                              />
                            ) : (
                              <div className="space-y-2 pb-[110px]">
                                {Array.from({ length: 8 }, (_, idx) => (
                                  <div key={`pl-sk-${idx}`} className="h-[52px] rounded-xl bg-[var(--bg-surface)]/75 animate-pulse" />
                                ))}
                              </div>
                            )}

                            {/* Floating Locate Current Playing Track Crosshair Button */}
                              <button
                                onClick={handleLocateCurrentTrack}
                                title="定位到当前正在播放的歌曲"
                                inert={!isCurrentTrackInVisibleList}
                                style={{
                                  opacity: isCurrentTrackInVisibleList ? 1 : 0,
                                  pointerEvents: isCurrentTrackInVisibleList ? 'auto' : 'none',
                                  background: 'var(--panel-bg, var(--bg-modal))',
                                  border: '1px solid var(--border-strong)',
                                  boxShadow: '0 8px 24px rgba(0,0,0,0.36)',
                                }}
                                className="fixed right-7 bottom-[92px] z-30 w-10 h-10 rounded-full flex items-center justify-center text-[var(--text-primary)] hover:text-[var(--accent)] hover:scale-105 active:scale-95 transition-all cursor-pointer glass-surface"
                              >
                                <Crosshair className="w-[18px] h-[18px]" strokeWidth={1.9} />
                              </button>
                    </div>
                  )}

                  {/* ── SEARCH RESULTS ──────────────────────────────────────────── */}
                  {route.kind === 'search' && visibleSearchData && (
                    <SearchView
                      key={key}
                      data={visibleSearchData}
                      activeSource={route.source}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `搜索 · ${visibleSearchData.keyword}`);
                      }}
                      onToggleLike={handleToggleLike}
                      onCollectTrack={(t) => setCollectTrack(t)}
                      onOpenArtist={(ar) =>
                        navigate({
                          kind: 'artist',
                          id: ar.id,
                          externalId: ar.externalId,
                          name: ar.name,
                          source: ar.source,
                        })
                      }
                      onOpenArtistFromTrack={handleOpenArtistFromTrack}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenPlaylist={(pl) => navigate({ kind: 'playlist', playlist: pl })}
                      onOpenMore={(section) =>
                        navigate({ kind: 'search_more', keyword: visibleSearchData.keyword, source: route.source, section })
                      }
                    />
                  )}

                  {/* ── SEARCH MORE SUB-PAGE ────────────────────────────────────── */}
                  {route.kind === 'search_more' && visibleSearchData && (
                    <SearchMoreView
                      key={key}
                      data={visibleSearchData}
                      section={route.section}
                      activeSource={route.source}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      userPlaylists={playlists}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `搜索 · ${visibleSearchData.keyword}`);
                      }}
                      onInsertNext={insertNext}
                      onToggleLike={handleToggleLike}
                      onAddToPlaylist={handleAddToPlaylist}
                      onOpenArtist={(ar) =>
                        navigate({
                          kind: 'artist',
                          id: ar.id,
                          externalId: ar.externalId,
                          name: ar.name,
                          source: ar.source,
                        })
                      }
                      onOpenArtistFromTrack={handleOpenArtistFromTrack}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenAlbumFromTrack={handleOpenAlbumFromTrack}
                      onOpenPlaylist={(pl) => navigate({ kind: 'playlist', playlist: pl })}
                      onBackToSearch={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'search' && prev.keyword === route.keyword && prev.source === route.source) {
                          goBack();
                        } else {
                          navigate({ kind: 'search', keyword: route.keyword, source: route.source });
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST DETAIL ───────────────────────────────────────────── */}
                  {route.kind === 'artist' && visibleArtistData && (
                    <ArtistView
                      key={key}
                      artist={visibleArtistData}
                      isDark={settings.isDark}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[]) => {
                        void handlePlayTrack(t, q, false, 0, `艺人热门 · ${visibleArtistData.name}`);
                      }}
                      onToggleLike={handleToggleLike}
                      onCollectTrack={(t) => setCollectTrack(t)}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onOpenAllTracks={() =>
                        navigate({
                          kind: 'artist_tracks',
                          id: visibleArtistData.id || route.id,
                          externalId: visibleArtistData.externalId || route.externalId,
                          name: visibleArtistData.name || route.name,
                          source: visibleArtistData.source || route.source,
                        })
                      }
                      onOpenAllAlbums={(tab) =>
                        navigate({
                          kind: 'artist_albums',
                          id: visibleArtistData.id || route.id,
                          externalId: visibleArtistData.externalId || route.externalId,
                          name: visibleArtistData.name || route.name,
                          source: visibleArtistData.source || route.source,
                          initialTab: tab,
                        })
                      }
                      onToggleFollow={async () => {
                        const next = !visibleArtistData.isFollowed;
                        const res = await rpc<{ ok: boolean; isFollowed: boolean }>('artist.follow', {
                          id: visibleArtistData.id,
                          externalId: visibleArtistData.externalId,
                          source: visibleArtistData.source,
                          follow: next,
                        });
                        if (res.ok) {
                          patchPage(p => p.artist ? {artist: {...p.artist, isFollowed: res.isFollowed}} : p);
                          showToast(res.isFollowed ? `已关注 ${visibleArtistData.name}` : `已取消关注 ${visibleArtistData.name}`);
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST ALL TRACKS ───────────────────────────────────────── */}
                  {route.kind === 'artist_tracks' && visibleArtistData && (
                    <ArtistTracksView
                      key={key}
                      artist={visibleArtistData}
                      currentTrack={player.track}
                      isPlaying={player.isPlaying}
                      isLoading={player.isLoading}
                      userPlaylists={playlists}
                      onPlayTrack={(t: TrackItem, q?: TrackItem[], force?: boolean) => {
                        void handlePlayTrack(t, q, !!force, 0, `艺人热门 · ${visibleArtistData.name}`);
                      }}
                      onInsertNext={insertNext}
                      onToggleLike={handleToggleLike}
                      onAddToPlaylist={handleAddToPlaylist}
                      onOpenArtist={handleOpenArtistFromTrack}
                      onOpenAlbumFromTrack={handleOpenAlbumFromTrack}
                      onBackToArtist={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'artist' && dataIdentity(prev) === dataIdentity(route)) {
                          goBack();
                        } else {
                          navigate({
                            kind: 'artist',
                            id: visibleArtistData.id || route.id,
                            externalId: visibleArtistData.externalId || route.externalId,
                            name: visibleArtistData.name || route.name,
                            source: visibleArtistData.source || route.source,
                          });
                        }
                      }}
                    />
                  )}

                  {/* ── ARTIST ALL ALBUMS ───────────────────────────────────────── */}
                  {route.kind === 'artist_albums' && visibleArtistData && (
                    <ArtistAlbumsView
                      key={key}
                      artist={visibleArtistData}
                      initialTab={route.initialTab}
                      onOpenAlbum={(al) => navigate({ kind: 'album', album: al })}
                      onBackToArtist={() => {
                        const prev = history[history.length - 2];
                        if (prev && prev.kind === 'artist' && dataIdentity(prev) === dataIdentity(route)) {
                          goBack();
                        } else {
                          navigate({
                            kind: 'artist',
                            id: visibleArtistData.id || route.id,
                            externalId: visibleArtistData.externalId || route.externalId,
                            name: visibleArtistData.name || route.name,
                            source: visibleArtistData.source || route.source,
                          });
                        }
                      }}
                    />
                  )}

                  {/* ── LISTENING STATS ─────────────────────────────────────────── */}
                  {route.kind === 'stats' && (
                    <div className="pb-[124px] space-y-6">
                      <div>
                        <h1 className="page-title">听歌统计</h1>
                        <p className="text-[12.5px] text-[var(--text-secondary)] mt-0.5">
                          {activeSource === 'QQ' ? 'QQ 音乐' : '网易云音乐'} 官方账号听歌数据
                        </p>
                      </div>

                      {statsData && (
                        <>
                          <div className="grid grid-cols-3 gap-4">
                            {statsData.summaryCards.map((c) => (
                              <div
                                key={c.label}
                                className="p-5 rounded-2xl bg-[var(--bg-surface)] border border-[var(--border-subtle)]"
                              >
                                <div className="text-[12px] text-[var(--text-secondary)]">{c.label}</div>
                                <div className="text-[26px] font-bold tracking-tight mt-1 tnum">{c.value}</div>
                              </div>
                            ))}
                          </div>

                          {statsData.rank.length > 0 && (
                            <section>
                              <h2 className="section-title mb-3">最常听的歌曲</h2>
                              <div className="space-y-1">
                                {statsData.rank.map((row) => (
                                  <div
                                    key={`${row.rank}-${row.track.id}`}
                                    onClick={() =>
                                      handlePlayTrack(
                                        row.track,
                                        statsData.rank.map((r) => r.track),
                                        false,
                                        0,
                                        '听歌统计 · 最常听'
                                      )
                                    }
                                    className="h-14 px-3 rounded-xl flex items-center gap-3 hover:bg-[var(--bg-hover)] cursor-pointer transition-colors"
                                  >
                                    <span className="w-7 text-center text-[13px] font-bold text-[var(--text-muted)] tnum">
                                      {row.rank}
                                    </span>
                                    <img
                                      src={resizeCoverUrl(row.track.thumbCoverUrl || row.track.coverUrl, 120)}
                                      alt=""
                                      className="w-10 h-10 cover-thumb object-cover bg-[var(--bg-surface)]"
                                    />
                                    <div className="min-w-0 flex-1">
                                      <div className="song-title truncate">{row.track.name}</div>
                                      <div className="song-meta truncate">
                                        <ArtistLinks track={row.track} onOpenArtist={handleOpenArtistFromTrack} />
                                      </div>
                                    </div>
                                    <span className="text-[12px] text-[var(--text-secondary)] tnum">{row.countText}</span>
                                  </div>
                                ))}
                              </div>
                            </section>
                          )}

                          {statsData.friends.length > 0 && (
                            <section>
                              <h2 className="section-title mb-3">好友今日听歌榜</h2>
                              <div className="grid grid-cols-2 gap-2.5">
                                {statsData.friends.map((f) => (
                                  <div
                                    key={f.rank}
                                    className="px-4 py-3 rounded-xl bg-[var(--bg-surface)] border border-[var(--border-subtle)] flex items-center justify-between"
                                  >
                                    <div className="flex items-center gap-3">
                                      <span className="text-[12.5px] font-bold text-[var(--text-muted)] tnum">{f.rank}</span>
                                      <span className="text-[13px] font-medium">{f.nickname}</span>
                                    </div>
                                    <span className="text-[12px] text-[var(--text-secondary)] tnum">{f.durationText}</span>
                                  </div>
                                ))}
                              </div>
                            </section>
                          )}
                        </>
                      )}
                    </div>
                  )}
                </div>
              </>}
            </PageScene>
          ))}
        </main>
      </div>

      {/* Bottom Floating Player Bar + 68px Pure-Black Scrim */}
      <PlayerBar
        desktopOpen={settings.desktopLyricsVisible}
        onDesktop={() => handleUpdateSettings({desktopLyricsVisible: !settings.desktopLyricsVisible})}
        player={player}
        glassEnabled={glassEnabled}
        onTogglePlay={() => send('player.togglePlay')}
        onPrev={() => send('player.prev')}
        onNext={() => send('player.next')}
        onSeek={handleSeek}
        onVolumeChange={(v) => send('player.setVolume', { volume: v })}
        onToggleMute={() => send('player.toggleMute')}
        onCyclePlayMode={handleCyclePlayMode}
        onCollect={() => setCollectTrack(player.track)}
        onToggleLike={() => handleToggleLike(player.track)}
        onOpenLyrics={() => setLyricsOpen(true)}
        onOpenArtist={handleOpenArtistFromTrack}
        onOpenQueue={handleOpenQueue}
        onOpenAudioSettings={() => setAudioOpen(true)}
      />

      </div>
      {/* Fullscreen Immersive Lyrics Overlay */}
      <LyricsOverlay
        open={lyricsOpen}
        player={player}
        settings={settings}
        lyrics={lyrics}
        isFullscreen={isFullscreen}
        onClose={() => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
        }}
        onTogglePlay={() => send('player.togglePlay')}
        onPrev={() => send('player.prev')}
        onNext={() => send('player.next')}
        onSeek={handleSeek}
        onVolumeChange={(v) => send('player.setVolume', { volume: v })}
        onToggleMute={() => send('player.toggleMute')}
        onCyclePlayMode={handleCyclePlayMode}
        onToggleLike={() => handleToggleLike(player.track)}
        onOpenQueue={handleOpenQueue}
        onOpenAudioSettings={() => setAudioOpen(true)}
        onOpenArtist={(artist) => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
          handleOpenArtistFromTrack(artist);
        }}
        onOpenAlbum={(track) => {
          if (resizingWindow.current) return;
          if (isFullscreen) send('window.setFullscreen', { enable: false });
          setLyricsOpen(false);
          handleOpenAlbumFromTrack(track);
        }}
        fsPhase={fsPhase}
        onToggleMaximize={() => {
          if (resizingWindow.current) return;
          if (isFullscreen) resizeLyricsWindow(false);
          else send('window.toggleMaximize');
        }}
        onToggleFullscreen={() => resizeLyricsWindow(!isFullscreen)}
        onUpdateSettings={handleUpdateSettings}
      />

      {/* Queue Drawer */}
      <QueueDrawer
        open={queueOpen}
        queue={queueTracks}
        onEdit={async (action, from, to) => {
          sentQueue.current = null;
          try {
            const updated = await rpc<TrackItem[]>('player.editQueue', {
              action, from, to, count: queueTracks.length,
              track: queueTracks[from], target: queueTracks[to],
            });
            setQueueTracks(updated);
          } catch { showToast('调整待播清单失败，请重试'); }
        }}
        queueSource={player.queueSource}
        currentTrack={player.track}
        onClose={() => setQueueOpen(false)}
        onPlayTrack={(t) => handlePlayTrack(t)}
        onOpenArtist={(artist) => {
          if (lyricsOpen) {
            if (resizingWindow.current) return;
            if (isFullscreen) send('window.setFullscreen', { enable: false });
            setLyricsOpen(false);
          }
          handleOpenArtistFromTrack(artist);
        }}
      />

      <SettingsModal
        open={settingsOpen}
        initialTab={settingsTab}
        version={version}
        activeSource={activeSource}
        accounts={accounts}
        settings={settings}
        onClose={() => setSettingsOpen(false)}
        onUpdateSettings={handleUpdateSettings}
        onSwitchSource={handleSwitchSource}
        onSetQualityForSource={setQuality}
        onToast={showToast}
      />
      <AudioCenterModal
        accounts={accounts}
        open={audioOpen}
        track={player.track}
        activeSource={activeSource}
        settings={settings}
        audioStatus={player.audioStatus}
        audioDevices={audioDevices}
        eqPresets={eqPresets}
        eqFrequencies={eqFrequencies}
        onClose={() => setAudioOpen(false)}
        onSetQualityForSource={setQuality}
        onSwitchDevice={async (index, name) => {
          const res = await rpc<{ ok: boolean; devices: AudioDeviceDto[] }>('audio.switchDevice', { index, name });
          if (res.devices) setAudioDevices(res.devices);
        }}
        onRefreshDevices={async () => {
          const devs = await rpc<AudioDeviceDto[]>('audio.getDevices');
          setAudioDevices(devs || []);
        }}
        onSetExclusive={async (enabled) => {
          const res = await rpc<{ ok: boolean; enabled: boolean }>('audio.setExclusive', { enabled });
          setSettings((s) => ({ ...s, exclusiveMode: res.enabled }));
        }}
        onSetEqualizer={async (enabled, preset, bands) => {
          setSettings((s) => ({ ...s, eqEnabled: enabled, eqPreset: preset, eqBands: bands }));
          await rpc('audio.setEqualizer', { enabled, preset, bands });
        }}
        onSetSpatial={async (mode, depth, clarity, loudnessNorm) => {
          setSettings((s) => ({
            ...s,
            spatialMode: mode,
            spatialDepth: depth,
            spatialClarity: clarity,
            loudnessNormEnabled: loudnessNorm,
          }));
          await rpc('audio.setSpatial', { mode, depth, clarity, loudnessNorm });
        }}
      />

      {collecting && (
        <div {...collectModal.props} className="fixed inset-0 z-[55] grid place-items-center bg-black/40" onClick={() => setCollectTrack(null)}>
          <section role="dialog" aria-label="收藏到歌单" className="w-[360px] max-h-[min(456px,85vh)] overflow-y-auto rounded-[22px] glass-panel bg-[var(--panel-bg,var(--bg-modal))] p-5 shadow-2xl" onClick={e => e.stopPropagation()}>
            <div className="flex justify-between mb-3">
              <h2 className="font-semibold">收藏到歌单</h2>
              <button onClick={() => setCollectTrack(null)} aria-label="关闭"><X size={16}/></button>
            </div>
            {!playlists.some(pl => pl.isMine && pl.source === collecting.source) && <p className="text-sm">当前平台暂无可用歌单</p>}
            {playlists.filter(pl => pl.isMine && pl.source === collecting.source).map(pl => (
              <button key={pl.externalId || pl.id} className="w-full truncate text-left text-[13px] px-3 py-2 rounded-lg hover:bg-[var(--bg-hover)] cursor-pointer"
                onClick={() => { setCollectTrack(null); handleAddToPlaylist(pl, collecting); }}>{pl.name}</button>
            ))}
          </section>
        </div>
      )}
      {/* v1.4.0 First-Launch What's New Modal */}
      <WhatsNewModal open={whatsNewOpen} version={version} onClose={handleCloseWhatsNew} />

      {/* First-Launch Sidebar & Playlists Guide Coachmark (shown right after What's New) */}
      {sidebarGuideOpen && !whatsNewOpen && !lyricsOpen && !settingsOpen && !audioOpen && !sidebarOpen && (
        <>
          <div
            aria-hidden="true"
            className="coach-ring pointer-events-none fixed left-[14px] top-[9px] w-[40px] h-[40px] rounded-[12px] border-2 border-[var(--accent)] z-[58]"
          />
          <div
            role="dialog"
            aria-label="侧边栏与歌单新功能指引"
            style={{
              background: 'var(--panel-bg, var(--bg-modal))',
              border: '1px solid var(--border-strong)',
              boxShadow: '0 18px 46px rgba(0, 0, 0, 0.36)',
            }}
            className="popover-enter glass-panel fixed left-[78px] top-[12px] w-[328px] z-[58] rounded-[16px] p-4 text-[var(--text-primary)]"
          >
            {/* Left-pointing caret aligned with top-left PureTune icon (Y=29px) */}
            <span
              aria-hidden="true"
              style={{
                background: 'var(--panel-bg, var(--bg-modal))',
                borderLeft: '1px solid var(--border-strong)',
                borderBottom: '1px solid var(--border-strong)',
              }}
              className="pointer-events-none absolute -left-[6px] top-[13px] w-3 h-3 rotate-45"
            />
            <div className="flex items-start justify-between gap-2">
              <div className="flex items-center gap-2">
                <span className="px-2 py-0.5 rounded-full text-[10.5px] font-semibold bg-[var(--accent-soft)] text-[var(--accent)]">
                  新功能指引
                </span>
                <span className="text-[13.5px] font-bold">侧边栏与歌单快捷入口</span>
              </div>
              <button
                onClick={dismissSidebarGuide}
                aria-label="关闭指引"
                className="w-6 h-6 rounded-md hover:bg-[var(--bg-hover)] flex items-center justify-center text-[var(--text-secondary)] hover:text-[var(--text-primary)] cursor-pointer shrink-0"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            </div>

            <div className="mt-2.5 space-y-2 text-[12.5px] leading-relaxed text-[var(--text-secondary)]">
              <p>
                <span className="font-semibold text-[var(--text-primary)]">1. 点击左上角 PureTune 图标</span>
                ，可展开或收起侧边栏，快速搜索并浏览「创建的歌单」「收藏的歌单」「收藏的专辑」。
              </p>
              <p>
                <span className="font-semibold text-[var(--text-primary)]">2. 极简窄栏模式</span>
                ：侧边栏收起后，仅展示你已展开分组的歌单/专辑封面，未展开分组自动折叠不占地。
              </p>
            </div>

            <div className="mt-3.5 flex items-center justify-end gap-2">
              <button
                onClick={dismissSidebarGuide}
                className="px-3 h-8 rounded-full text-[12px] font-medium text-[var(--text-secondary)] hover:text-[var(--text-primary)] hover:bg-[var(--bg-hover)] transition-colors cursor-pointer"
              >
                知道了
              </button>
              <button
                onClick={() => {
                  dismissSidebarGuide();
                  setSidebarOpen(true);
                }}
                className="px-3.5 h-8 rounded-full bg-[var(--accent)] hover:brightness-110 text-white text-[12px] font-semibold transition cursor-pointer"
              >
                展开侧边栏试试
              </button>
            </div>
          </div>
        </>
      )}

      {/* Floating Toast with smooth enter/exit motion */}
      {toast && (
        <div
          key={toast.id}
          data-leaving={toast.leaving ? 'true' : undefined}
          style={{
            background: 'var(--panel-bg, var(--bg-modal))',
            border: '1px solid var(--border-strong)',
            boxShadow: '0 10px 30px rgba(0,0,0,0.38)',
          }}
          className="toast-pill fixed top-14 left-1/2 z-[60] px-4 py-2 rounded-full text-[12.5px] font-medium glass-surface flex items-center gap-2 pointer-events-none"
        >
          <Sparkles className="w-3.5 h-3.5 text-[var(--accent)]" />
          {toast.msg}
        </div>
      )}
    </div>
  );
}

const HomeAura = React.memo(function HomeAura({top, bottom}: {top: string; bottom: string}) {
  const colors = top + '|' + bottom;
  const [base, setBase] = useState(colors);
  const [incoming, setIncoming] = useState('');
  React.useLayoutEffect(() => {
    if (!incoming && base !== colors) setIncoming(colors);
  }, [base, incoming, colors]);
  useEffect(() => {
    if (!incoming) return;
    const timer = window.setTimeout(() => { setBase(incoming); setIncoming(''); }, 960);
    return () => clearTimeout(timer);
  }, [incoming]);
  return <>{[base, incoming].filter(Boolean).map(pair => {
    const [a, b] = pair.split('|');
    return <div key={pair} className="home-aura absolute inset-0"
      data-incoming={pair === incoming}
      onAnimationEnd={() => {
        if (pair === incoming) { setBase(pair); setIncoming(''); }
      }}
      style={{'--aura-top': a, '--aura-bottom': b} as React.CSSProperties} />;
  })}</>;
});
