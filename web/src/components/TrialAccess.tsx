import {useState, useEffect, useRef} from 'react';
import {onEvent, rpc} from '../bridge';
import type {AppSettingsDto} from '../types';

type Trial = {source: 'QQ' | 'Netease'; title:string; playable:boolean; at:number};
type Status = {active?: Trial; qq?: Trial; netease?: Trial};

function useStatus() {
  const [status, set] = useState<Status>({});
  const sequence = useRef(0);
  async function refresh(action = 'read', source?: string) {
    const seq = ++sequence.current;
    try {
      const data = await rpc<Status>('trial.status', {action, source});
      if (seq === sequence.current) set(data);
    } catch { if (seq === sequence.current) set({}); }
  }
  useEffect(() => {
    const unsubscribe = onEvent<Status>('trial.changed', data => {sequence.current++; set(data);});
    void refresh();
    return () => {sequence.current++; unsubscribe();};
  }, []);
  useEffect(() => {
    const times = [status.qq, status.netease].flatMap(t => t ? [t.at + 300000] : []);
    if (!times.length) return;
    const timer = setTimeout(() => void refresh(), Math.max(1000, Math.min(...times)-Date.now()+50));
    return () => clearTimeout(timer);
  }, [status]);
  return {status, refresh};
}

export function TrialBadge() {
  const {status: {active}, refresh} = useStatus();
  const [busy, setBusy] = useState(false);
  if (!active) return null;
  return <button disabled={busy} className="rounded-full px-3 py-1 text-xs bg-[var(--bg-surface)]"
    title={active.title+' · 可前往官方 App 查看活动，领取后点击复查本曲。结果以实际播放为准。'}
    onClick={async () => {setBusy(true); try {await refresh('check');} finally {setBusy(false);}}}>
    {active.source === 'QQ' ? 'QQ 音乐' : '网易云'} · {busy ? '检查中' : active.playable ? '本曲已获取播放地址' : '试听受限 · 复查免费听'}
  </button>;
}

export function TrialPreferences({settings,update}: {settings:AppSettingsDto; update:(p:Partial<AppSettingsDto>)=>void}) {
  const {status, refresh} = useStatus();
  return <section className="rounded-xl p-4 space-y-3 bg-[var(--bg-surface)] text-sm">
    <h3 className="font-semibold">免费听歌提醒</h3>
    <p className="text-xs text-[var(--text-secondary)]">如遇试听限制，可在官方 App 查看活动。领取后点击主界面右上角复查本曲。仅保留最近 5 分钟的检查结果，实际权限由平台决定。</p>
    {(['netease', 'qq'] as const).map(id => {
      const key = id === 'qq' ? 'qqTrialReminder' : 'neteaseTrialReminder';
      const name = id === 'qq' ? 'QQ 音乐' : '网易云音乐';
      const item = status[id];
      return <div key={id} className="flex items-center gap-3">
        <span className="w-20">{name}</span>
        <select aria-label={name+'提醒范围'} value={settings[key] ?? 0}
          onChange={e=>update({[key]:Number(e.target.value)})}>
          <option value={0}>关闭</option><option value={1}>仅本平台</option><option value={2}>全局提醒</option>
        </select>
        <span className="truncate flex-1 text-xs">{item ? new Date(item.at).toLocaleTimeString()+' · '+item.title+(item.playable?' · 可用地址':' · 播放受限'):'暂无记录'}</span>
        {item && <button onClick={()=>refresh('clear', item.source)}>清除</button>}
      </div>;
    })}
    <label className="flex gap-2"><input type="checkbox" checked={!!settings.recheckTrialAccess}
      onChange={e=>update({recheckTrialAccess:e.target.checked})}/>遇到限制后自动复查本曲，最多三次</label>
  </section>;
}
