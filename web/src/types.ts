export type MusicSource = 'Netease' | 'QQ' | 'Local';

export type TrackArtist = {id: number; externalId: string; name: string; source: MusicSource};

export interface TrackItem {
  artistList?: TrackArtist[];
  id: number;
  cloudSongId: number;
  source: MusicSource;
  externalId: string;
  mediaMid: string;
  name: string;
  artists: string;
  primaryArtistId: number;
  externalArtistId: string;
  albumId: number;
  externalAlbumId: string;
  album: string;
  coverUrl: string;
  thumbCoverUrl: string;
  durationMs: number;
  durationText: string;
  fee: number;
  index: number;
  isLiked: boolean;
}

export interface PlaylistItem {
  id: number;
  externalId: string;
  externalKind: number;
  source: MusicSource;
  name: string;
  coverUrl: string;
  thumbCoverUrl: string;
  trackCount: number;
  playCountText: string;
  creatorName: string;
  description: string;
  isMine: boolean;
  isLikedPlaylist: boolean;
}

export interface AlbumItem {
  id: number;
  externalId: string;
  source: MusicSource;
  name: string;
  artistName: string;
  coverUrl: string;
  size: number;
  yearText: string;
  dateText?: string;
  publishTimeMs?: number;
}

export interface ArtistSuggestion {
  id: number;
  externalId: string;
  source: MusicSource;
  name: string;
  avatarUrl: string;
}

export interface LyricWord {
  startMs: number;
  durationMs: number;
  text: string;
}

export interface LyricLine {
  cueMs?: number;
  timeMs: number;
  durationMs: number;
  text: string;
  translation: string;
  romaji: string;
  hasTimedWords: boolean;
  words: LyricWord[];
}

export interface AccountsState {
  netease: {
    isLoggedIn: boolean;
    userId: number;
    nickname: string;
    avatarUrl: string;
    vipLabel: string;
    isVip: boolean;
    isSvip: boolean;
  };
  qq: {
    isLoggedIn: boolean;
    nickname: string;
    avatarUrl: string;
    vipLabel: string;
    isVip: boolean;
    isSvip: boolean;
  };
}

export interface AppSettingsDto {
  neteaseTrialReminder?: number;
  qqTrialReminder?: number;
  recheckTrialAccess?: boolean;
  themePreset: string;
  isDark: boolean;
  glassIntensity: string;
  glassOpacity: number;
  crystalGlassMode: boolean;
  coverAmbientOnHome: boolean;
  lyricsBackgroundStyle: string;
  enableLyricBlur: boolean;
  enableCoverRhythm: boolean;
  lyricsPerformance?: number;
  rhythmHz?: number;
  flowHz?: number;
  enableLyricsVisualizer: boolean;
  showLyricsTranslation: boolean;
  showLyricsRomaji: boolean;
  enableWordByWordLyrics: boolean;
  autoHideImmersiveControls: boolean;
  autoHideOnCoverFocusPage: boolean;
  pauseFadeMs: number;
  autoDeviceAudioProfile: boolean;
  taskbarCoverPreview: boolean;
  quality: number;
  neteaseQuality: number;
  qqQuality: number;
  eqEnabled: boolean;
  eqPreset: string;
  eqBands: number[];
  spatialMode: string;
  spatialDepth: number;
  spatialClarity: number;
  loudnessNormEnabled: boolean;
  exclusiveMode: boolean;
  desktopLyricsWords?: 'Follow' | 'Smart' | 'Timed' | 'Line';
  desktopLyricsGameMode?: boolean;
  recheckLogin?: boolean;
  desktopLyricsVisible: boolean;
  desktopLyricsOnMinimize: boolean;
  desktopLyricsClickThrough: boolean;
  desktopLyricsTopmost: boolean;
  desktopLyricsImmersiveFade: boolean;
  enableGlobalHotkeys: boolean;
  hotkeyPlayPause: string;
  hotkeyNext: string;
  hotkeyPrev: string;
  hotkeyVolUp: string;
  hotkeyVolDown: string;
}

export interface SystemInfoDto {
  memoryMb: number;
  neteaseStreamsMb?: number;
  qqStreamsMb?: number;
  diskCacheMb: number;
  tempCacheDir: string;
  launchAtStartup: boolean;
  launchAtStartupSilent: boolean;
  sleepChoice: number;
  sleepStatusText: string;
}

export interface AudioStatusDto {
  summary: string;
  isExclusive: boolean;
  sampleRate: number;
  trackSampleRate: number;
  deviceName: string;
  anyDsp: boolean;
}

export interface PlayerStateDto {
  canUseHeartbeat: boolean;
  isLoading: boolean;
  clientPlayId?: number;
  queueSource?: string;
  isPlaying: boolean;
  track: TrackItem | null;
  positionMs: number;
  durationMs: number;
  volume: number;
  isMuted: boolean;
  playMode: number; // 0: seq, 1: single, 2: shuffle, 3: heartbeat
  quality: number;
  qualityBadge: string;
  editorialColor: string;
  deepBaseColor?: string;
  primaryColor?: string;
  secondaryColor?: string;
  accentColor: string;
  chorus: { startMs: number; endMs: number } | null;
  audioStatus: AudioStatusDto;
}

export interface AudioDeviceDto {
  index: number;
  name: string;
  isDefault: boolean;
  isCurrent: boolean;
}

export interface EqPresetDto {
  key: string;
  name: string;
  bands: number[];
}

export interface BootstrapPayload {
  version: string;
  activeSource: MusicSource;
  accounts: AccountsState;
  playlists: PlaylistItem[];
  collectedAlbums: AlbumItem[];
  settings: AppSettingsDto;
  player: PlayerStateDto;
  lyrics: LyricLine[];
  eqPresets: EqPresetDto[];
  eqFrequencies: number[];
  audioDevices: AudioDeviceDto[];
  window: { isMaximized: boolean; isFullscreen: boolean };
}

export type RouteView =
  | { kind: 'discover' }
  | { kind: 'daily' }
  | { kind: 'playlist'; playlist: PlaylistItem }
  | { kind: 'album'; album: AlbumItem }
  | { kind: 'artist'; id: number; externalId: string; name: string; source: MusicSource }
  | { kind: 'artist_tracks'; id: number; externalId: string; name: string; source: MusicSource }
  | { kind: 'artist_albums'; id: number; externalId: string; name: string; source: MusicSource; initialTab?: 'all' | 'albums' | 'singles' }
  | { kind: 'cloud' }
  | { kind: 'local' }
  | { kind: 'search'; keyword: string; source: 'QQ' | 'Netease' }
  | { kind: 'search_more'; keyword: string; source: 'QQ' | 'Netease'; section: 'artists' | 'albums' | 'tracks' | 'playlists' }
  | { kind: 'stats' };
