import { useEffect, useState } from 'react';
import type { TrackItem, PlaylistItem, MusicSource } from '../types';
import { rpc } from '../bridge';

type Target = {playlist:PlaylistItem; kind:string};
type Choices = {token:string; targets:Target[]};
type Edit = {action:'delete'|'edit'; from:number; to:number; question:string};
type Props = {
  track:TrackItem | null; from:PlaylistItem | null; activeSource:MusicSource;
  notify:(text:string)=>void; close:()=>void; onChange:(deleted?:string)=>void;
  onOpen:(playlist:PlaylistItem)=>void;
};

export function PlaylistManager({track,from,activeSource,notify,close,onChange,onOpen}: Props) {
  const [choices, set] = useState<Choices>();
  const [error, warn] = useState('');
  const [busy, wait] = useState(false);
  const [confirm, ask] = useState<Edit>();
  const [name, type] = useState('');
  const [source, select] = useState<MusicSource>('Local');
  const [revision, reload] = useState(0);
  useEffect(() => {
    let live = true;
    set(undefined);
    rpc<Choices>('playlist.targets',{track}).then(result => {
      if (live) set(result);
    }).catch(()=>{ if (live) warn('无法读取可编辑歌单，请重新打开。'); });
    return () => {live=false;};
  },[revision,track]);
  const options = choices?.targets ?? [];
  const original = options.findIndex(({playlist:p})=>p.source === from?.source && p.id === from.id &&
    p.externalId === from.externalId && p.externalKind === from.externalKind);
  const native = (t:Target)=>t.kind === '写入平台';
  const platform = (s:MusicSource)=>s === 'QQ' ? 'QQ 音乐' : s === 'Local' ? '本机' : '网易云音乐';
  async function submit(edit?:Edit) {
    if (!choices || busy) return;
    wait(true); warn('');
    try {
      const result = await rpc<string>('playlist.edit',{token:choices.token,
        ...(edit ? {action:edit.action, from:edit.from, to:edit.to} : {action:'create',name,source})});
      notify(result);
      onChange(edit?.action === 'delete' ? options[edit.from].playlist.externalId : undefined);
      if (edit?.action === 'edit') close();
      else type('');
    } catch(e) {
      warn(e instanceof Error ? e.message : '未确认操作结果，请刷新歌单核对');
    } finally { wait(false); ask(undefined); reload(n=>n+1); }
  }
  return <div className="fixed inset-0 z-[65] grid place-items-center bg-black/40"
    onClick={()=>{if(!busy) close();}} onKeyDown={e=>{e.stopPropagation(); if (e.key === 'Escape' && !busy) close();}}>
    <section role="dialog" aria-label="管理歌单" className="glass-panel w-[400px] max-h-[80vh] overflow-auto rounded-[22px] p-5 shadow-2xl text-sm bg-[var(--bg-modal)]"
      onClick={e=>e.stopPropagation()}>
      <header className="flex justify-between mb-4"><b className="truncate">{track ? (from?'移动或移除 · ':'收藏 · ')+track.name : '新建 / 本机歌单'}</b>
        <button className="shrink-0" onClick={close} disabled={busy}>关闭</button></header>
      {error && <p role="alert">{error}</p>}
      {busy ? <p>正在确认歌单状态…</p> : confirm ? <>
        <p>{confirm.question}</p>
        <div className="flex justify-end gap-4 mt-5"><button onClick={()=>ask(undefined)}>取消</button>
          <button className="text-[var(--accent)]" onClick={()=>submit(confirm)}>确认</button></div>
      </> : choices ? <>
        {!from && <form className="flex mb-4 gap-2" onSubmit={e=>{e.preventDefault();void submit();}}>
          <select aria-label="新建位置" value={source} onChange={e=>select(e.target.value as MusicSource)}>
            <option value="Local">本机混合</option><option value={activeSource}>{platform(activeSource)}</option>
          </select>
          <input maxLength={64} aria-label="歌单名称" placeholder="新歌单名称" value={name} onChange={e=>type(e.target.value)}
            className="min-w-0 flex-1 px-2 bg-[var(--bg-surface)] rounded-lg"/>
          <button disabled={!name.trim()}>新建</button>
        </form>}
        {from && original < 0 ? <p>暂时无法确认歌单归属，请刷新后再试。</p> : <>
          {from && <button className="mb-3 text-[var(--accent)]" onClick={()=>ask({action:'edit',from:original,to:-1,
            question:'确认从「'+from.name+'」移除这首歌？'+options[original].kind})}>从「{from.name}」移除</button>}
          <p className="text-xs text-[var(--text-secondary)] mb-2">{from ? '移动至同类歌单。跨平台请使用收藏。' :
            track ? '仅本机附加的歌曲保留原音源，不写入平台。' : '本机歌单可混合不同平台和本地音乐。'}</p>
          {!options.length && <p>暂无可用歌单</p>}
          {options.map((t,i) => {
            const pl=t.playlist;
            if (from && (i === original || native(t) !== native(options[original]))) return null;
            return <div key={i} className="flex gap-3 items-center hover:bg-[var(--bg-hover)] rounded-lg p-2">
              <button className="flex-1 text-left truncate" onClick={()=>track ? ask({action:'edit',from:original,to:i,
                question:(from?'确认移动到':'确认收藏到')+'「'+pl.name+'」？'+platform(pl.source)+' · '+t.kind}) : onOpen(pl)}>
                {pl.name}<span className="block text-xs text-[var(--text-secondary)]">
                {platform(pl.source)} · {t.kind} · {pl.trackCount} 首</span>
              </button>
              {!track && pl.source==='Local' && <button onClick={()=>ask({action:'delete',from:i,to:-1,
                question:'确认删除本机歌单「'+pl.name+'」？将保留音频文件。'})}>删除</button>}
            </div>;
          })}
        </>}
      </> : !error && <p>正在读取歌单…</p>}
    </section>
  </div>;
}
