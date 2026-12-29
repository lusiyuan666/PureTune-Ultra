import {useState, useEffect, useRef} from 'react';
import type { TrackItem } from '../types';
import {rpc} from '../bridge';

type Status = {global:number; song:number; match?:string; canMatch:boolean; local:boolean};

export function TimingMenu({track, onClose}: {track:TrackItem; onClose:()=>void}) {
  const [state, set] = useState<Status>();
  const [busy, wait] = useState(false);
  const [message, tell] = useState('');
  const [source, platform] = useState(track.source === 'QQ' ? 'QQ' : 'Netease');
  const [query, type] = useState([track.name, track.artists].join(' '));
  const [items, list] = useState<TrackItem[]>([]);
  const request = useRef(0);
  async function run(action:string, data:Record<string, unknown> = {}) {
    const seq = ++request.current;
    wait(true); tell('');
    try {
      const result = await rpc<Status | TrackItem[]>('lyrics.edit', {action, track, ...data});
      if (seq !== request.current) return;
      if (Array.isArray(result)) {
        list(result);
        if (!result.length) tell('没有匹配结果');
      } else set(result);
    } catch(e) { if (seq === request.current) tell(e instanceof Error ? e.message : '请求失败，请重试'); }
    finally { if (seq === request.current) wait(false); }
  }
  useEffect(() => { void run('read'); return () => { request.current++; }; }, []);
  return <div role="dialog" aria-label="校时与匹配" onKeyDown={e => {e.stopPropagation(); if (e.key === 'Escape') onClose();}}
    onDoubleClick={e => e.stopPropagation()} onMouseDown={e=>e.stopPropagation()}
    className="glass-panel absolute top-10 left-0 w-80 max-h-[70vh] overflow-auto rounded-2xl p-4 text-sm text-[var(--text-primary)] space-y-3">
    <div className="flex justify-between"><b>歌词校时</b><button onClick={onClose}>关闭</button></div>
    {state && <fieldset disabled={busy} className="space-y-3">
      {(['global','song'] as const).map(k => <div key={k} className="flex justify-between items-center">
        {k === 'global' ? '全局' : '本曲'}
        {[-1,0,1].map(n => <button key={n} disabled={k === 'song' && !state.canMatch}
          className="rounded-lg py-1 px-2 hover:bg-black/10" title={n ? '每次调整 0.1 秒' : '重置'}
          onClick={() => run(k, {value:n ? state[k]+n : 0})}>
          {n < 0 ? '提前' : n > 0 ? '延后' : (state[k]/10).toFixed(1)+' 秒'}</button>)}
      </div>)}
      <div className="text-xs">合计偏移 {((state.global+state.song)/10).toFixed(1)} 秒 · 点击数值重置</div>
      <label className="flex gap-2 text-xs"><input type="checkbox" checked={state.local}
        onChange={e=>run('local',{enabled:e.target.checked})}/>本地缺少歌词时联网搜索歌名与歌手</label>
      {state.canMatch && <>
        <div className="flex justify-between gap-2"><b className="truncate">{state.match || '匹配其他版本'}</b>
          <button className="shrink-0" onClick={()=>run('reset')}>恢复默认</button></div>
        <form className="flex gap-2" onSubmit={e=>{e.preventDefault();list([]);void run('search',{source,query});}}>
          <select value={source} onChange={e=>{platform(e.target.value);list([]);}}>
            <option value="Netease">网易云</option><option value="QQ">QQ</option>
          </select>
          <input aria-label="关键词" value={query} onChange={e=>{type(e.target.value);list([]);}} className="min-w-0 flex-1"/>
          <button>搜索</button>
        </form>
        {items.map((t,i)=><button key={i} onClick={()=>run('match',{candidate:t})}
          className="block w-full text-left truncate hover:text-[var(--accent)]">{t.name} · {t.artists} {t.durationText}</button>)}
      </>}
    </fieldset>}
    <div role="status">{busy ? '处理中…' : message}</div>
  </div>;
}
