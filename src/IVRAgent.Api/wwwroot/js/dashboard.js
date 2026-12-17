/* Nova Command Center — full multi-page UI wired to live Voice Center APIs (no sample DB). */
const $=s=>document.querySelector(s), $$=s=>[...document.querySelectorAll(s)];
const byId=id=>document.getElementById(id);
const esc=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const flowTitle=f=>f.title||nice(f.name||f.Name||'Flow');
const nice=s=>String(s||'—').replaceAll('_',' ').replace(/^\w/,c=>c.toUpperCase());
const SAFE=k=>{try{return localStorage.getItem(k)}catch(e){return null}}, SAVE=(k,v)=>{try{localStorage.setItem(k,v)}catch(e){}};
const icon=(id,cls='i')=>`<svg class="${cls}"><use href="#i-${id}"/></svg>`;
const initials=n=>String(n||'?').replace(/[^A-Za-z0-9 ]/g,'').split(/\s+/).filter(Boolean).slice(0,2).map(w=>w[0]).join('').toUpperCase()||'#';
const AVC=['var(--brand)','var(--violet)','var(--teal)','var(--amber)','var(--sky)','var(--rose)'];
const avColor=n=>AVC[[...String(n)].reduce((s,c)=>s+c.charCodeAt(0),0)%AVC.length];
const parseD=s=>{if(!s)return null;const d=new Date(s);return isNaN(d)?null:d};
const fTime=s=>{const d=parseD(s);return d?d.toLocaleTimeString([],{hour:'2-digit',minute:'2-digit'}):'—'};
const fDate=s=>{const d=parseD(s);return d?d.toLocaleDateString([],{month:'short',day:'numeric'})+' · '+fTime(s):'—'};
const fDur=n=>{if(n==null||n==='')return'—';n=Math.round(+n||0);return `${Math.floor(n/60)}m ${String(n%60).padStart(2,'0')}s`};
const fMoney=(n,d=3)=>'$'+(+n||0).toFixed(d);
const sum=(arr,f)=>arr.reduce((s,x)=>s+(+f(x)||0),0);
const avg=(arr,f)=>{const a=arr.map(f).filter(v=>v!=null&&!isNaN(+v));return a.length?a.reduce((s,v)=>s+(+v),0)/a.length:0};
const countBy=(arr,f)=>arr.reduce((o,x)=>{const k=f(x)||'unknown';o[k]=(o[k]||0)+1;return o},{});
const CAT_C=['var(--c1)','var(--c2)','var(--c3)','var(--c4)','var(--c5)'];
const catColor=i=>CAT_C[i%CAT_C.length];

let data=null, analysis=[], flows=[], session={authenticated:false,displayName:null}, meetings={available:false,reason:null,meetings:[]}, jobs={available:false,reason:null,jobs:[]}, users={available:false,users:[]}, leadStatus={}, leadBoard=null;
let busy=false, current='overview', dismissed=new Set();
let callFilter='all', callQuery='', sortKey='startedAt', sortDir=-1, sevFilter='all', outFilter='all', callsView='list', catFilter='all', callCat='all', catView='mix';
let page=0; const pageSize=12;
let hmCells=[];
const CATS=[['demo','Demo','#3E5BEF','cal'],['forward','Forward','#14B8A6','arrow'],['unknown','Unknown','#F59E0B','alert'],['project','Project','#8B5CF6','book'],['quotes','Quotes','#94A3B8','inbox']];
// Where the call went, from the call history: the desk it ended at (endFlow) or the key the caller pressed (menuChoice). Only a call that shows neither is guessed from its AI review.
const FLOW_CAT={tracking_desk:'project',demo_request:'demo',quotes_desk:'quotes',callback_request:'forward',satisfaction_check:'forward'};
const catOf=c=>{const f=String(c.endFlow||'').toLowerCase(), m=String(c.menuChoice||'').toLowerCase();
  if(FLOW_CAT[f])return FLOW_CAT[f];
  if(/project/.test(m))return'project'; if(/demo/.test(m))return'demo'; if(/quote/.test(m))return'quotes'; if(/marketing|team|person|speak/.test(m))return'forward';
  const a=A(c.callSid||c.CallSid);const i=String(a.Intent||'').toLowerCase();const o=String(a.Outcome||c.outcome||c.status||'').toLowerCase();
  if(/quote/.test(i))return'quotes';
  if(/demo|book/.test(i)||/demo/.test(o))return'demo';
  if(/project|details|payment|info/.test(i)||/info_given/.test(o))return'project';
  if(/speak|transfer|human|forward|agent|team|callback/.test(i)||/transfer|callback|abandon/.test(o)||a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1')return'forward';
  if(i&&i!=='unknown')return'project';
  return'unknown'};
const catMeta=k=>CATS.find(x=>x[0]===k)||CATS.find(x=>x[0]==='unknown');

const OUT={completed:['Completed','var(--teal)','p-green'],'in-progress':['In progress','var(--brand)','p-blue'],busy:['Busy','var(--amber)','p-amber'],'no-answer':['No answer','var(--rose)','p-red'],failed:['Failed','var(--rose)','p-red'],canceled:['Canceled','var(--gray)','p-gray'],demo_booked:['Demo booked','var(--c1)','p-green'],demo_requested:['Demo requested','var(--c2)','p-blue'],info_given:['Info given','var(--c3)','p-sky'],callback_requested:['Callback requested','var(--c4)','p-amber'],abandoned:['Abandoned','var(--rose)','p-red'],transferred:['Transferred','var(--c2)','p-blue']};
const oMeta=o=>OUT[String(o||'').toLowerCase()]||[nice(o),'var(--gray)','p-gray'];
function pill(v){const s=String(v||'').toLowerCase();if(OUT[s])return `<span class="pill ${OUT[s][2]}">${OUT[s][0]}</span>`;
  const cl=/fail|negative|high|cancel|abandon/.test(s)?'p-red':/pending|requested|medium|retry|open|new|review|progress/.test(s)?'p-amber':/done|complete|synced|positive|active|scheduled|closed/.test(s)?'p-green':/contacted|booked/.test(s)?'p-blue':'p-gray';
  return `<span class="pill ${cl}">${nice(v)}</span>`}
const scoreC=v=>v>=70?'var(--brand)':'var(--rose)';
const scoreCell=v=>v==null||v===''?'—':`<span class="score num" style="--c:${scoreC(+v)}">${Math.round(+v)}<span class="mini"><i style="width:${Math.max(2,Math.min(100,+v))}%;background:${scoreC(+v)}"></i></span></span>`;
const who=(n,sub)=>`<div class="who"><div class="av" style="background:${avColor(n)};color:#fff">${initials(n)}</div><div><b>${esc(n)}</b>${sub?`<small>${esc(sub)}</small>`:''}</div></div>`;
const labelOf=(c,a)=>nameOf(c)||(a&&(a.CallerNumber||a.caller))||'Unknown caller';

const NAV=[['Command',[['overview','Overview','grid'],['calls','Call history','inbox'],['webphone','Web phone','phone'],['appointments','Appointments','cal'],['leads','Leads & requests','users']]],
 ['Intelligence',[['analytics','AI analytics','chart'],['insights','Conversation insights','spark'],['performance','Call performance','zap'],['jobs','Post-call processing','loop']]],
 ['Admin',[['knowledge','Knowledge & data','book'],['admin','Users & access','shield']]]];
const TITLES=Object.fromEntries(NAV.flatMap(g=>g[1]).map(n=>[n[0],n[1]]));
const PAGE_PERM={overview:'page.overview',calls:'page.calls',webphone:'page.webphone',appointments:'page.appointments',leads:'page.leads',analytics:'page.analytics',insights:'page.insights',performance:'page.performance',jobs:'page.jobs',knowledge:'page.knowledge',admin:'page.admin'};
let permissions=new Set();
const can=key=>permissions.has(key);
const canAny=keys=>keys.some(can);
const allowedNav=()=>NAV.map(g=>[g[0],g[1].filter(n=>can(PAGE_PERM[n[0]]))]).filter(g=>g[1].length);
function firstPage(){for(const g of NAV)for(const n of g[1])if(n[0]!=='webphone'&&can(PAGE_PERM[n[0]]))return n[0];return null}
function ensurePage(){
  if(!(PAGES[current]&&can(PAGE_PERM[current]))){
    const blocked=!!PAGES[current];
    const next=firstPage();
    if(!next){current='';return false}
    current=next;
    try{history.replaceState(null,'','#'+current)}catch(e){}
    if(blocked)toast('You do not have access to that page.');
  }
  const crumb=$('#crumb');if(crumb)crumb.textContent=TITLES[current]||'Overview';
  return true
}
function deniedPage(){return `<div class="empty"><div class="ico t-amber">${icon('alert')}</div><b style="color:var(--ink)">You do not have access to this page</b>Ask an administrator to assign your account a role.</div>`}

const deletedCalls=new Set();
function calls(){return (data?.calls||[]).filter(c=>!deletedCalls.has(c.callSid))}
function live(){return data?.live||[]}
function kpis(){return data?.kpis||{}}
function charts(){return data?.charts||{}}
function insightsData(){return data?.insights||{}}
function A(sid){return analysis.find(a=>a.CallSid===sid||a.callSid===sid)||{}}
function nameOf(c){return c?.caller||c?.CallerNumber||'Unknown caller'}
function anVal(a,k){return a?.[k]??a?.[k?.charAt(0).toLowerCase()+k?.slice(1)]}

function rangeParams(){const now=new Date(),r=byId('range').value;let a=new Date(now),b=new Date(now);a.setHours(0,0,0,0);b.setHours(23,59,59,999);
  if(r==='yesterday'){a.setDate(a.getDate()-1);b=new Date(a);b.setHours(23,59,59,999)}
  else if(/^\d+$/.test(r))a.setDate(a.getDate()-Number(r)+1);
  else if(r==='month')a.setDate(1);
  else if(r==='custom'){a=new Date(byId('fromDate').value||a.toISOString().slice(0,10));b=new Date(byId('toDate').value||b.toISOString().slice(0,10));b.setHours(23,59,59,999)}
  return`from=${encodeURIComponent(a.toISOString())}&to=${encodeURIComponent(b.toISOString())}`}

async function api(url,opts){const r=await fetch(url,{credentials:'same-origin',cache:'no-store',...opts});if(r.status===401){location.href='/login';throw new Error('auth')}return r}

async function load(silent){if(busy)return;busy=true;try{
  const sess=await api('/api/auth/session').catch(()=>null);
  if(sess&&sess.ok){session=await sess.json();permissions=new Set(Array.isArray(session.permissions)?session.permissions:[]);updateMe()}
  else permissions=new Set();
  const before=current;
  if(!ensurePage()){$('#view').innerHTML=deniedPage();buildNav();return}
  const range=rangeParams();
  const review=canAny([PAGE_PERM.overview,PAGE_PERM.calls,PAGE_PERM.leads,PAGE_PERM.analytics,PAGE_PERM.insights,PAGE_PERM.performance]);
  const [dash,anRes,flowRes,meetRes,jobRes,userRes,leadRes,boardRes]=await Promise.all([
    api('/api/dashboard/data?'+range),
    review?api('/api/analysis?'+range+'&limit=200').catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.knowledge)?api('/api/setup/flows').catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.appointments)?api('/api/dashboard/meetings?'+range).catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.jobs)?api('/api/dashboard/jobs?'+range).catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.admin)?api('/api/dashboard/users').catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.leads)?api('/api/dashboard/leads').catch(()=>null):Promise.resolve(null),
    can(PAGE_PERM.leads)?api('/api/dashboard/lead-board?'+range).catch(()=>null):Promise.resolve(null)
  ]);
  if(jobRes&&jobRes.ok){jobs=await jobRes.json();if(!Array.isArray(jobs.jobs))jobs.jobs=[];}else jobs={available:false,reason:'The post-call jobs could not be loaded.',jobs:[]};
  if(userRes&&userRes.ok){users=await userRes.json();if(!Array.isArray(users.users))users.users=[];}else users={available:false,users:[]};
  if(meetRes&&meetRes.ok){meetings=await meetRes.json();if(!Array.isArray(meetings.meetings))meetings.meetings=[];}
  else meetings={available:false,reason:'The meetings could not be loaded.',meetings:[]};
  if(!dash||!dash.ok){if(dash&&dash.status===403){$('#view').innerHTML=deniedPage();buildNav();return}throw new Error('dashboard')}
  data=await dash.json();
  if(Array.isArray(data?.calls))data.calls=data.calls.filter(c=>!deletedCalls.has(c.callSid));
  if(anRes&&anRes.ok){const j=await anRes.json();analysis=j.calls||j.items||[];}
  else analysis=[];
  analysis=analysis.filter(a=>!deletedCalls.has(a.CallSid||a.callSid));
  if(flowRes&&flowRes.ok){const j=await flowRes.json();flows=j.loaded||j.flows||[];if(!Array.isArray(flows))flows=[];}
  if(leadRes&&leadRes.ok){const j=await leadRes.json();const next={};(j.leads||[]).forEach(x=>{if(x.callSid&&(x.status==='new'||x.status==='contacted'||x.status==='done'))next[x.callSid]=x.status});leadStatus=next}
  else if(leadRes&&!silent) toast('Lead status could not be loaded.');
  if(boardRes&&boardRes.ok){const j=await boardRes.json();if(j.available===false){if(!Array.isArray(leadBoard))leadBoard=null;if(!silent)toast(j.reason||'Leads could not be grouped.')}else leadBoard=Array.isArray(j.customers)?j.customers:[]}
  else if(!silent)leadBoard=null;
  // Silent auto-refresh keeps other pages still (avoids Latest calls blink) and redraws the leads board.
  if(silent&&before===current){refreshBadges();if(current==='leads')render(true)}
  else{render(false);refreshBadges()}
}catch(e){if(e.message!=='auth'){if(!silent)toast('Dashboard data could not be refreshed.')}if(!data)$('#view').innerHTML=`<div class="empty"><div class="ico t-rose">${icon('alert')}</div><b style="color:var(--ink)">Unable to load dashboard</b>Check that the app is running and you are signed in.</div>`}
finally{busy=false}}

function updateMe(){const n=session.displayName||'Operator';byId('meName').textContent=n;byId('meAv').textContent=initials(n);const role=byId('meRole');if(role)role.textContent=session.role||'No role'}
function updateTopCal(){}

function toast(t){const e=$('#toast');e.querySelector('span').textContent=t;e.classList.add('show');clearTimeout(e._t);e._t=setTimeout(()=>e.classList.remove('show'),2600)}
function applyTheme(t){if(t)document.documentElement.setAttribute('data-theme',t);else document.documentElement.removeAttribute('data-theme');const dark=t?t==='dark':matchMedia('(prefers-color-scheme: dark)').matches;const href=`#i-${dark?'sun':'moon'}`;$$('[data-theme-ico]').forEach(u=>{u.setAttribute('href',href);u.setAttribute('xlink:href',href)})}
function toggleTheme(){const cur=document.documentElement.getAttribute('data-theme')||(matchMedia('(prefers-color-scheme: dark)').matches?'dark':'light');const n=cur==='dark'?'light':'dark';applyTheme(n);SAVE('nova-theme',n)}
function toggleSide(){$('#sidebar').classList.toggle('open')}
function go(id){if(id==='webphone'){if(!can(PAGE_PERM.webphone)){toast('You do not have access to that page.');return}location.href='/phone';return}if(!PAGES[id]||!can(PAGE_PERM[id])){const next=firstPage();if(!next){toast('You do not have access to that page.');return}if(PAGES[id])toast('You do not have access to that page.');id=next}current=id;closeDrawer();$('#sidebar').classList.remove('open');$('#crumb').textContent=TITLES[id]||nice(id);buildNav();render();window.scrollTo({top:0,behavior:'smooth'});try{history.replaceState(null,'','#'+id)}catch(e){}}

function buildNav(){const att=attention().length;const leadN=leadItems().filter(x=>x.status==='new').length;
  $('#nav').innerHTML=allowedNav().map(g=>`<div class="navlabel">${g[0]}</div>`+g[1].map(n=>{
    if(n[0]==='webphone')return `<a class="navbtn" href="/phone">${icon(n[2])}${n[1]}</a>`;
    return `<button class="navbtn ${current===n[0]?'active':''}" type="button" onclick="go('${n[0]}')">${icon(n[2])}${n[1]}${n[0]==='leads'&&leadN?`<span class="badge">${leadN}</span>`:''}${n[0]==='overview'&&att?`<span class="badge">${att}</span>`:''}</button>`;
  }).join('')).join('')}

function attention(){const items=[];const seen=new Set();
  live().forEach(x=>{const id='l'+x.callSid;seen.add(x.callSid);items.push({id,ico:'phone',t:'t-teal',title:`Live call · ${safe(x.caller)}`,sub:`${safe(x.status)} · ${fDur(x.durationSeconds)}`,act:()=>openCall(encodeURIComponent(x.callSid))})});
  analysis.filter(a=>a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1').forEach(a=>{const sid=a.CallSid;if(seen.has(sid))return;seen.add(sid);const c=calls().find(x=>x.callSid===sid);items.push({id:'h'+sid,ico:'headset',t:'t-rose',title:`Human follow-up · ${labelOf(c)}`,sub:a.Summary||a.NeedsHumanReason||'Flagged by AI review',act:()=>openCall(encodeURIComponent(sid))})});
  leadItems().filter(r=>r.status==='new').forEach(r=>{const sid=r.openCallSid||r.id;if(!sid||seen.has(sid)||(r.requests||[]).some(q=>seen.has(q.callSid)))return;seen.add(sid);const kind=String(r.priority||'').toLowerCase()==='request'?'cal':(/high/.test(String(r.priority||''))?'flag':'users');items.push({id:'r'+sid,ico:kind,t:/high/.test(String(r.priority||''))?'t-rose':'t-amber',title:`${nice(r.priority==='request'?'New request':r.priority)} · ${r.name}`,sub:r.reason||r.phone||'Open lead',act:()=>openCall(encodeURIComponent(sid))})});
  return items.filter(i=>!dismissed.has(i.id))}
function qItem(it){return `<div class="qi" data-q="${it.id}"><div class="ico ${it.t}">${icon(it.ico)}</div><div class="body" onclick="runQ('${it.id}')"><b>${esc(it.title)}</b><small>${esc(it.sub)}</small></div><button class="done" type="button" onclick="resolveQ('${it.id}')" aria-label="Mark resolved">${icon('check')}</button></div>`}
function runQ(id){const it=attention().find(i=>i.id===id);it&&it.act()}
function resolveQ(id){dismissed.add(id);$$(`[data-q="${id}"]`).forEach(e=>e.classList.add('gone'));toast('Marked as resolved');setTimeout(()=>{refreshBadges();if(current==='overview')render(true)},420)}
const emptyQ=()=>`<div class="ok"><div class="ck">${icon('check')}</div><div><b>All clear</b><span>Nothing needs your attention.</span></div></div>`;
function refreshBadges(){const n=attention().length;const b=$('#qcount');if(b){b.textContent=n;b.classList.toggle('has',!!n)}buildNav()}
function safe(v){return v==null||v===''?'—':String(v)}

function phead(desc,actions=''){return `<div class="phead rv" style="--i:0">${desc?`<div><p>${desc}</p></div>`:''}<div class="actions">${actions||''}</div></div>`}
function kpi(i,{label,ico,tone,value,fmt,suffix='',foot}){const show=value==null?'—':value;return `<div class="kpi rv" style="--i:${i}"><div class="kpi-main"><div class="kpi-left"><div class="ico ${tone||'t-brand'}">${icon(ico)}</div><div class="kpi-label">${label}</div></div><div class="kpi-right"><div class="big num" data-count="${value==null?'':(+value||0)}" data-fmt="${fmt||'int'}">${value==null?'—':(fmt==='dur'?fDur(value):fmt==='money'?fMoney(value):show)}${suffix&&value!=null?`<small>${suffix}</small>`:''}</div></div></div>${foot?`<div class="foot">${foot}</div>`:''}</div>`}
function hbars(items){const mx=Math.max(...items.map(x=>+x.v||0),1);return `<div class="hbars">${items.map(x=>`<div class="hb"><div class="lab"><span>${esc(x.l)}</span><b class="num">${x.fv??x.v}</b></div><div class="track"><i style="--w:${(+x.v||0)/mx*100}%;--c:${x.c||'var(--brand)'}"></i></div></div>`).join('')}</div>`}
function donut(segs,center,sub,sm){segs=(segs||[]).filter(x=>+x.v>0);const tot=segs.reduce((s,x)=>s+x.v,0)||1;let acc=0;
  const arcs=segs.map(s=>{const len=s.v/tot*100,o=acc;acc+=len;return `<circle class="seg" cx="21" cy="21" r="15.915" pathLength="100" stroke="${s.c}" style="--len:${Math.max(len-.8,0)};stroke-dashoffset:${-o}"/>`}).join('');
  return `<div class="donut-wrap${sm?' sm':''}"><div class="donut${sm?' sm':''}"><svg viewBox="0 0 42 42"><circle cx="21" cy="21" r="15.915" stroke="var(--surface-3)" fill="none" stroke-width="5.2"/>${arcs||''}</svg><div class="ctr"><b class="num">${center}</b><small>${sub}</small></div></div><div class="dlist">${segs.map(s=>`<div class="dl" style="--c:${s.c}"><i></i><span>${esc(s.l)}</span><b class="num">${s.v}</b><em>${Math.round(s.v/tot*100)}%</em></div>`).join('')||'<div class="empty">No data</div>'}</div></div>`}
function unavailableCard(title,msg){return `<section class="card pad rv" style="--i:2"><div class="empty"><div class="ico t-amber">${icon('alert')}</div><b style="color:var(--ink)">${esc(title)}</b>${esc(msg)}</div></section>`}
function countUp(root){root.querySelectorAll('[data-count]').forEach(el=>{const raw=el.dataset.count;if(raw==='')return;const to=+raw,fmt=el.dataset.fmt,suf=el.querySelector('small')?.outerHTML||'';const f=v=>fmt==='dur'?fDur(v):fmt==='money'?fMoney(v,3):Math.round(v).toLocaleString();
  if(matchMedia('(prefers-reduced-motion: reduce)').matches){el.innerHTML=f(to)+suf;return}const t0=performance.now(),D=900;
  const step=n=>{const p=Math.min((n-t0)/D,1),e=1-Math.pow(1-p,4);el.innerHTML=f(to*e)+suf;if(p<1)requestAnimationFrame(step)};requestAnimationFrame(step)})}

function catSummary(){const list=calls(),g=CATS.map(c=>[c[1],list.filter(x=>catOf(x)===c[0]).length]).sort((a,b)=>b[1]-a[1]);
  if(!list.length)return'No calls in this date range';
  return`<b>${list.length} calls</b> · ${CATS.length} categories · <b>${esc(g[0][0])}</b> is the largest (${Math.round(g[0][1]/(list.length||1)*100)}%)`}
function catMix(){const list=calls(),tot=list.length||1;
  const groups=CATS.map(([k,l,c])=>({k,l,c,rows:list.filter(x=>catOf(x)===k)})).sort((a,b)=>b.rows.length-a.rows.length);
  const tiles=groups.map((g,gi)=>{const n=g.rows.length,pct=Math.round(n/tot*100),big=gi===0&&n>0,an2=g.rows.map(x=>A(x.callSid)).filter(a=>a.CallSid||a.callSid),needN=followN(an2),sc=an2.filter(a=>a.AssistantScore!=null),rev=an2.length,avgT=n?fDur(avg(g.rows,x=>x.durationSeconds)):null,resolved=rev?`${rev-needN}/${rev}`:null,ai=sc.length?String(Math.round(avg(sc,a=>a.AssistantScore))):null;
    const rows=`<div><div class="cbc-rw">Avg time<b class="${avgT?'':'na'}">${avgT||'—'}</b></div><div class="cbc-rw">Resolved<b class="${resolved?'':'na'}">${resolved||'—'}</b></div><div class="cbc-rw">AI score<b class="${ai?'':'na'}">${ai||'—'}</b></div><div class="cbc-rw">Follow up<b class="${needN?'hum':'na'}">${n?needN:'—'}</b></div></div>`;
    const stats=`<div class="cbc-stats"><div class="cbc-stat"><small>Avg time</small><b class="${avgT?'':'na'}">${avgT||'—'}</b></div><div class="cbc-stat"><small>Resolved</small><b class="${resolved?'':'na'}">${resolved||'—'}</b></div><div class="cbc-stat"><small>AI score</small><b class="${ai?'':'na'}">${ai||'—'}</b></div><div class="cbc-stat"><small>Follow up</small><b class="${needN?'hum':'na'}">${n?needN:'—'}</b></div></div>`;
    return`<div class="cbc-tile ${big?'big':''} ${n?'':'zero'}" style="--c:${g.c};--i:${gi}" role="button" tabindex="0" onclick="openCatCalls('${g.k}')" onkeydown="if(event.key==='Enter'||event.key===' '){event.preventDefault();openCatCalls('${g.k}')}">
      <span class="cbc-hd"><u></u>${esc(g.l)}${big?'<span class="cbc-crown">Most calls</span>':(n?`<span class="cbc-go">Open →</span>`:'')}</span>
      <span class="cbc-bn"><b class="num">${n}</b><span>calls</span><span class="cbc-pc">${pct}%</span></span>
      <span class="cbc-shr"><i style="width:${pct}%"></i></span>
      ${n?(big?stats:rows):'<div class="cbc-none">No calls yet</div>'}
    </div>`});
  // Featured tile + 2×2 side grid (avoids row-span stretch / empty gap inside the big card)
  const hasFeat=groups[0]?.rows.length>0;
  return`<div class="cbc-bento${hasFeat?' has-feat':''}">${hasFeat?`${tiles[0]}<div class="cbc-side">${tiles.slice(1).join('')}</div>`:tiles.join('')}</div>`}
function heatmap(cols,{rowTotal=true,colTotal=true}={}){hmCells=[];let idx=0;const list=calls();
  const grid=CATS.map(([k])=>cols.map(col=>list.filter(c=>catOf(c)===k&&col.match(c))));
  const mx=Math.max(1,...grid.flat().map(r=>r.length));
  const cell=(rows,col,catK)=>{const n=rows.length,id=hmCells.push({rows,cat:catK,col})-1,a=n?28+n/mx*62:0,hc=col.warn?'var(--rose)':'var(--brand)';
    const tip=n?`<b>${catK?catMeta(catK)[1]+' · ':''}${col.tl||col.l}</b><br>${rows.map(c=>`${esc(nameOf(c))} · ${fTime(c.startedAt)}`).join('<br>')}`:'';
    return n?`<td class="v" style="--a:${a};--hc:${hc};--i:${idx++};${a>58?'color:#fff':''}" onclick="hmOpen(${id})" data-tip="${tip}">${n}</td>`:`<td class="z" style="--i:${idx++}"></td>`};
  const totRow=colTotal?`<tr class="tot"><th class="rh">All</th>${cols.map((col,j)=>{const n=CATS.reduce((s,_,i)=>s+grid[i][j].length,0);return`<td class="t">${n||''}</td>`}).join('')}${rowTotal?`<td class="t">${list.length}</td>`:''}</tr>`:'';
  return`<div class="hmwrap"><table class="hm"><thead><tr><th class="rh"></th>${cols.map(c=>`<th>${c.l}</th>`).join('')}${rowTotal?'<th>Total</th>':''}</tr></thead><tbody>
  ${CATS.map(([k,l,c],i)=>`<tr><th class="rh"><span class="cattag" style="--c:${c}"><i></i>${l}</span></th>${cols.map((col,j)=>cell(grid[i][j],col,k)).join('')}${rowTotal?`<td class="t">${grid[i].reduce((s,r)=>s+r.length,0)}</td>`:''}</tr>`).join('')}
  ${totRow}</tbody></table></div>`}
function hmOpen(id){const h=hmCells[id];if(!h)return;if(h.rows.length===1)return openCall(encodeURIComponent(h.rows[0].callSid));openCatCalls(h.cat||'all',h.col.outcome||'all')}
function openCatCalls(cat,filter){callQuery='';callCat=cat||'all';callFilter=filter||'all';callsView='list';go('calls')}
function catOutcome(){const order=['demo_booked','demo_requested','info_given','callback_requested','abandoned','transferred','completed','failed','no-answer','busy'];
  const present=order.filter(o=>analysis.some(a=>String(a.Outcome||'').toLowerCase()===o)||calls().some(c=>String(c.status||'').toLowerCase()===o))
    .concat([...new Set(analysis.map(a=>String(a.Outcome||'').toLowerCase()).filter(Boolean))].filter(o=>!order.includes(o)));
  const cols=(present.length?present:['completed']).map(o=>({l:oMeta(o)[0],outcome:o,warn:/abandon|callback|fail|no-answer|busy/.test(o),match:c=>{const a=A(c.callSid);return String(a.Outcome||c.status||'').toLowerCase()===o}}));
  return`${heatmap(cols)}<div class="legend hmleg"><span><i class="sw" style="background:color-mix(in srgb,var(--brand) 60%,var(--surface-2))"></i>Resolved outcome</span><span><i class="sw" style="background:color-mix(in srgb,var(--rose) 60%,var(--surface-2))"></i>Needs follow-up</span><span style="color:var(--muted)">Darker = more calls · click a cell to open</span></div>`}
function catHours(){const H=Array.from({length:12},(_,i)=>7+i);const list=calls();
  const cols=H.map(h=>({l:String(h).padStart(2,'0'),tl:`${String(h).padStart(2,'0')}:00–${String(h+1).padStart(2,'0')}:00`,match:c=>{const d=parseD(c.startedAt);return d&&d.getHours()===h}}));
  const busiest=H.map(h=>[h,list.filter(c=>{const d=parseD(c.startedAt);return d&&d.getHours()===h}).length]).sort((a,b)=>b[1]-a[1])[0];
  return`${heatmap(cols)}<div class="legend hmleg"><span><i class="sw" style="background:color-mix(in srgb,var(--brand) 60%,var(--surface-2))"></i>Calls in that hour</span><span style="color:var(--muted)">Busiest: ${String(busiest?.[0]??0).padStart(2,'0')}:00 with ${busiest?.[1]??0} calls · click a cell to open</span></div>`}

/* ================= Pages ================= */
function overview(){
  const k=kpis(),c=calls(),L=live(),att=attention(),ch=charts();
  const needN=followN(analysis);
  const inV=+(ch.direction?.incoming||k.incoming||0), outV=+(ch.direction?.outgoing||k.outgoing||0), aiV=+(k.aiHandled||0);
  const mixMax=Math.max(inV,outV,aiV,needN,1);
  return `
  ${phead('Live operations for your AI voice agent — KPIs, outcomes, and attention items from real call data.')}
  <div class="ov-shell rv" style="--i:1">
    <div class="ov-kpis kpi-bar g3">
      ${kpi(1,{label:'Calls in period',ico:'phone',tone:'t-brand',value:k.total??0,foot:`<b>${k.completed??0}</b> completed · <b>${k.active??0}</b> active`})}
      ${kpi(2,{label:'AI handled',ico:'spark',tone:'t-violet',value:k.aiHandled??0,foot:`Incoming <b>${k.incoming??0}</b> · outgoing <b>${k.outgoing??0}</b>`})}
      ${kpi(3,{label:'Avg duration',ico:'clock',tone:'t-teal',value:k.avgDurationSeconds,fmt:'dur',foot:`Talk time <b>${k.totalMinutes==null?'—':(+k.totalMinutes).toFixed(1)+' min'}</b>`})}
    </div>
    <div class="ov-live">${kpi(4,{label:'Live now',ico:'headset',tone:'t-rose',value:L.length,foot:L.length?'Twilio conversations in progress':'No active Twilio calls'})}</div>
    <section class="card pad cbc-card"><div class="chead"><div><h3>Calls by category</h3><p>${catSummary()}</p></div>
      <div class="seg">${[['mix','Breakdown'],['outcome','By outcome'],['hour','By hour']].map(([key,l])=>`<button type="button" class="${catView===key?'on':''}" onclick="setCatView('${key}')">${l}</button>`).join('')}</div></div>
      <div class="cbc-body">${catView==='mix'?catMix():catView==='outcome'?catOutcome():catHours()}</div>
    </section>
    <section class="card pad att ${att.length?'':'clear'}" id="queueCard"><div class="chead ah"><div><h3>Needs attention</h3><p>Live calls, new requests, and AI follow-ups</p></div><span class="count ${att.length?'has':''}" id="qcount">${att.length}</span></div>
      <div class="queue" id="queue">${att.length?att.slice(0,12).map(qItem).join('')+(att.length>12?`<button class="btn sm" type="button" style="width:100%;margin-top:8px" onclick="go('leads')">View all ${att.length}</button>`:'') :emptyQ()}</div></section>
    <section class="card ov-latest"><div class="tools"><div><h3>Latest calls</h3><small>Most recent first</small></div><button class="link" type="button" onclick="go('calls')">View all ${c.length}${icon('arrow')}</button></div>
      <div class="tw"><table><thead><tr><th>Caller</th><th>Time</th><th>Duration</th><th>Status</th><th>Category</th></tr></thead><tbody>
        ${[...c].slice(0,6).map(row=>{const cm=catMeta(catOf(row));return `<tr class="click" onclick="openCall('${encodeURIComponent(row.callSid)}')"><td>${who(nameOf(row),row.direction||'')}</td><td class="num">${fDate(row.startedAt)}</td><td class="num">${fDur(row.durationSeconds)}</td><td>${pill(row.status)}</td><td><span class="cattag" style="--c:${cm[2]}"><i></i>${esc(cm[1])}</span></td></tr>`}).join('')||`<tr><td colspan="5"><div class="empty">No calls yet</div></td></tr>`}
      </tbody></table></div></section>
    <section class="card pad mix"><div class="chead"><div><h3>Call mix</h3><p>Direction and AI handling</p></div></div>
      <div class="mix-list">
        <div class="mix-label"><span>Incoming</span><strong class="num">${inV}</strong></div><div class="mix-track"><i style="--mix-width:${(inV/mixMax*100).toFixed(1)}%;--mix-color:var(--brand)"></i></div>
        <div class="mix-label"><span>Outgoing</span><strong class="num">${outV}</strong></div><div class="mix-track"><i style="--mix-width:${(outV/mixMax*100).toFixed(1)}%;--mix-color:var(--teal)"></i></div>
        <div class="mix-label"><span>Handled by AI</span><strong class="num">${aiV}</strong></div><div class="mix-track"><i style="--mix-width:${(aiV/mixMax*100).toFixed(1)}%;--mix-color:var(--teal)"></i></div>
        <div class="mix-label"><span>Follow up</span><strong class="num">${needN}</strong></div><div class="mix-track"><i style="--mix-width:${(needN/mixMax*100).toFixed(1)}%;--mix-color:var(--amber)"></i></div>
      </div>
      <div style="margin-top:12px;font-size:var(--fs-sub);color:var(--muted)">${esc(data?.coverage?.source?`History source: ${data.coverage.source}`:'')}</div>
    </section>
  </div>`}

// Leads: one card per customer. Requests from every qualifying call stay on that card. The column follows the requests: any new request puts the card in New.
// Until the grouped board is available, each qualifying call is still its own card.
const REQ_KIND={demo_request:'Demo request',callback_request:'Callback request',satisfaction_check:'Message for the team'};
function groupStatus(reqs){const s=reqs.map(r=>r.status==='contacted'||r.status==='done'?r.status:'new');return s.includes('new')?'new':s.includes('contacted')?'contacted':'done'}
function leadColumn(id){
  if(Array.isArray(leadBoard)){const c=leadBoard.find(x=>x.id===id);if(c){const reqs=(c.requests||[]).filter(r=>r&&r.callSid&&!deletedCalls.has(r.callSid));if(reqs.length)return groupStatus(reqs)}}
  const s=leadStatus[id];return s==='contacted'||s==='done'?s:'new'}
function leadHeading(name,phone){const n=String(name||'').trim();return n||phone||'Unknown caller'}
function leadItems(){
  if(Array.isArray(leadBoard))return leadItemsFromBoard();
  const flagged=leadsFromReviews(), seen=new Set(flagged.map(x=>x.id));
  const saved=calls().filter(c=>c.requestSaved&&!seen.has(c.callSid)).map(c=>({id:c.callSid,requestId:c.requestId||null,name:leadHeading(A(c.callSid).CustomerName,labelOf(c)),
    reason:`${REQ_KIND[String(c.endFlow||'').toLowerCase()]||'Request'} saved during the call`,phone:c.caller||'',status:leadColumn(c.callSid),when:c.startedAt,priority:'request'}));
  return [...flagged,...saved]}
function leadItemsFromBoard(){
  const out=[];
  for(const c of leadBoard){
    const reqs=(Array.isArray(c.requests)?c.requests:[]).filter(r=>r&&r.callSid&&!deletedCalls.has(r.callSid));
    if(!reqs.length)continue;
    const top=reqs[0];
    out.push({id:c.id,openCallSid:top.callSid,name:c.name||'Unknown caller',phone:c.phone||'',status:groupStatus(reqs),priority:top.priority||'medium',reason:top.reason||'',when:top.when||null,requests:reqs});
  }
  return out}
function leadsFromReviews(){
  return analysis.filter(a=>a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1'||String(a.Outcome||'').toLowerCase().includes('callback')||String(a.Intent||'').toLowerCase().includes('callback')||String(a.LeadPriority||'').toLowerCase()==='high')
    .map(a=>{const c=calls().find(x=>x.callSid===a.CallSid);return{id:a.CallSid,name:leadHeading(a.CustomerName,labelOf(c)),reason:(a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1'?a.NeedsHumanReason:null)||a.Summary||nice(a.Intent),phone:c?.caller||'',status:leadColumn(a.CallSid),when:c?.startedAt||a.StartedAt,priority:a.LeadPriority||'medium'}})}
const leadHistoryOpen=new Set();
function leadCard(r){
  const reqs=Array.isArray(r.requests)?r.requests.filter(q=>q&&q.callSid):[];
  const latest=reqs[0]||r;
  const open=encodeURIComponent(latest.callSid||r.openCallSid||r.id);
  const head=`<div class="kt"><b>${esc(r.name)}</b><span class="tag">${nice(latest.priority||r.priority)}</span></div>`;
  const phone=`<div class="meta"><span>${icon('phone')}${esc(r.phone||'—')}</span></div>`;
  const current=`<p>${esc(latest.reason||r.reason||'')}</p><div class="meta"><span>${icon('clock')}${fDate(latest.when||r.when)}</span></div>`;
  const older=reqs.slice(1);
  let history='';
  if(older.length){
    const expanded=leadHistoryOpen.has(r.id);
    const lines=older.map(q=>`<div class="hist" onclick="leadHistOpen(event,'${encodeURIComponent(q.callSid)}')"><p>${esc(q.reason||'')}</p><div class="meta"><span class="tag">${nice(q.priority)}</span><span>${icon('clock')}${fDate(q.when)}</span><span>${esc(nice(q.status||'new'))}</span></div><div class="meta"><span class="sid">${esc(q.callSid)}</span></div></div>`).join('');
    history=`<div class="rh"><button type="button" class="rh-btn" data-id="${esc(r.id)}" aria-expanded="${expanded?'true':'false'}" onclick="leadHistoryToggle(event)"><span>Request History</span>${icon('arrow')}</button><div class="rh-panel"${expanded?'':' hidden'}>${lines}</div></div>`;
  }
  return `<div class="kc" data-lead="${esc(r.id)}" onclick="leadOpen(event,'${open}')">${head}${phone}${current}${history}</div>`;
}
let leadDragId=null, leadDragging=false;
function leadHistoryToggle(e){
  e.stopPropagation();
  e.preventDefault();
  const btn=e.currentTarget;
  const id=btn.getAttribute('data-id')||'';
  const panel=btn.nextElementSibling;
  const open=btn.getAttribute('aria-expanded')!=='true';
  btn.setAttribute('aria-expanded',open?'true':'false');
  if(panel)panel.hidden=!open;
  if(open)leadHistoryOpen.add(id);else leadHistoryOpen.delete(id);
}
function leadOpen(e,id){if(leadDragging)return;if(e.target.closest&&(e.target.closest('.hist')||e.target.closest('.rh-btn')))return;openCall(id)}
function leadHistOpen(e,id){e.stopPropagation();if(leadDragging)return;openCall(id)}
function leadDragStart(e){leadDragId=e.currentTarget.dataset.lead||'';leadDragging=true;e.dataTransfer.setData('text/plain',leadDragId);e.dataTransfer.effectAllowed='move';e.currentTarget.classList.add('drag')}
function leadDragEnd(e){e.currentTarget.classList.remove('drag');$$('#view .col.over').forEach(c=>c.classList.remove('over'));setTimeout(()=>{leadDragging=false},200)}
function leadDragOver(e){if(!leadDragId)return;e.preventDefault();e.dataTransfer.dropEffect='move';e.currentTarget.classList.add('over')}
function leadDragLeave(e){if(e.currentTarget.contains(e.relatedTarget))return;e.currentTarget.classList.remove('over')}
function leadDrop(e){e.preventDefault();const col=e.currentTarget.getAttribute('data-col');const id=leadDragId;e.currentTarget.classList.remove('over');leadDragId=null;if(!id||!col||leadColumn(id)===col)return;const g=Array.isArray(leadBoard)?leadBoard.find(c=>c.id===id):null;if(g)moveGroup(g,col);else moveLead(id,col)}
async function moveLead(id,status){
  const prev=leadStatus[id];leadStatus[id]=status;render(true);refreshBadges();
  try{
    const r=await api('/api/dashboard/leads/'+encodeURIComponent(id),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({status})});
    if(!r.ok)throw new Error('save');
    const j=await r.json();if(j.status)leadStatus[id]=j.status;
  }catch(err){
    if(prev)leadStatus[id]=prev;else delete leadStatus[id];
    render(true);refreshBadges();
    if(err.message!=='auth')toast('The lead could not be moved.');
  }
}
async function moveGroup(g,status){
  const reqs=(g.requests||[]).filter(r=>r&&r.callSid);
  const prev=reqs.map(r=>({sid:r.callSid,status:r.status}));
  g.status=status;reqs.forEach(r=>{r.status=status;leadStatus[r.callSid]=status});render(true);refreshBadges();
  try{
    for(const r of reqs){
      const res=await api('/api/dashboard/leads/'+encodeURIComponent(r.callSid),{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({status})});
      if(!res.ok)throw new Error('save');
      const j=await res.json();if(j.status){r.status=j.status;leadStatus[r.callSid]=j.status}
    }
  }catch(err){
    prev.forEach(p=>{const r=reqs.find(x=>x.callSid===p.sid);if(r)r.status=p.status;if(p.status)leadStatus[p.sid]=p.status;else delete leadStatus[p.sid]});
    render(true);refreshBadges();
    if(err.message!=='auth')toast('The lead could not be moved.');
    load();
  }
}
function bindLeadDnD(){
  if(current!=='leads')return;
  $$('#view .kc[data-lead]').forEach(card=>{card.draggable=true;card.addEventListener('dragstart',leadDragStart);card.addEventListener('dragend',leadDragEnd)});
  $$('#view .col[data-col]').forEach(col=>{col.addEventListener('dragover',leadDragOver);col.addEventListener('dragleave',leadDragLeave);col.addEventListener('drop',leadDrop)});
}

function callsPage(){
  const c=calls(),k=kpis();
    const intents=countBy(analysis,a=>a.Intent||'unknown');
  const cats=Object.entries(intents).sort((a,b)=>b[1]-a[1]).map(([key,count],i)=>({key,label:nice(key),count,pct:Math.round(count/Math.max(analysis.length,1)*100),color:catColor(i),aiResolved:analysis.filter(a=>(a.Intent||'unknown')===key&&!(a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1')).length}));
  const listPane=`<div class="tools"><div class="seg" id="outSeg">${[['all','All'],['done','Done'],['follow','Follow up'],['early','Ended early'],['quiet','No conversation'],['problem','Problem'],['checks','Has checks']].map(([o,l])=>`<button type="button" class="${callFilter===o?'on':''}" onclick="setCallFilter('${o}')">${l}</button>`).join('')}</div>
    <div class="filters"><label class="input">${icon('search')}<input id="cq" placeholder="Search caller or outcome…" value="${esc(callQuery)}" oninput="callQuery=this.value;drawCalls()"></label></div></div>
    <div class="tw"><table><thead><tr>
      <th>Caller</th><th>Direction</th><th>Started</th><th>Duration</th><th>Result</th><th>Headline</th><th>Caller mood</th><th></th>
    </tr></thead><tbody id="ctb"></tbody></table></div>
    <div class="tfoot"><span id="cfoot"></span><div><button class="btn sm" type="button" id="prevPage" onclick="page=Math.max(0,page-1);drawCalls()">Previous</button> <button class="btn sm" type="button" id="nextPage" onclick="page++;drawCalls()">Next</button></div></div>`;
  const breakPane=`<div class="break-wrap"><div class="break-cats">
    <button class="break-cat ${catFilter==='all'?'on':''}" type="button" onclick="setCatFilter('all')"><i class="cdot" style="--c:var(--brand)"></i><span>All intents</span><span class="meta"><b>${analysis.length}</b></span></button>
    ${cats.map(c=>`<button class="break-cat ${catFilter===c.key?'on':''}" type="button" onclick='setCatFilter(${JSON.stringify(c.key)})'><i class="cdot" style="--c:${c.color}"></i><span>${esc(c.label)}</span><span class="meta"><b>${c.count}</b>${c.pct}%</span></button>`).join('')||'<div class="empty">No analysis intents yet</div>'}
  </div><div class="break-main"><div class="tw"><table><thead><tr><th>Caller</th><th>Started</th><th>Intent</th><th>Outcome</th><th>AI score</th><th></th></tr></thead><tbody id="btb"></tbody></table></div><div class="tfoot"><span id="bfoot"></span></div></div></div>`;
  return `${phead('Every conversation in the selected period, joined with AI review scores when available.',`<button class="btn sm" type="button" onclick="exportCSV()">${icon('down')}Export CSV</button>`)}
  <div class="kpi-bar g4">
    ${kpi(1,{label:'Total calls',ico:'phone',tone:'t-brand',value:k.total??c.length,foot:'Selected date range'})}
    ${kpi(2,{label:'Completed',ico:'check-c',tone:'t-teal',value:k.completed??0,foot:`Missed <b>${k.missed??0}</b> · failed <b>${k.failed??0}</b>`})}
    ${kpi(3,{label:'AI handled',ico:'spark',tone:'t-violet',value:k.aiHandled??0,foot:'At least one AI reply'})}
    ${kpi(4,{label:'Follow up',ico:'headset',tone:'t-blue',value:followN(analysis),foot:'Calls with something to do'})}
  </div>
  <div class="tabs rv" style="--i:5;margin-bottom:14px">
    <button type="button" class="${callsView==='list'?'on':''}" onclick="callsView='list';render(true)">List</button>
    <button type="button" class="${callsView==='breakdown'?'on':''}" onclick="callsView='breakdown';render(true)">Breakdown</button>
  </div>
  <section class="card rv" style="--i:6">${callsView==='breakdown'?breakPane:listPane}</section>`}

function drawCalls(){
  if(callsView==='breakdown'){drawBreakdown();return}
  const q=callQuery.toLowerCase();
  const matchCall=c=>{if(callFilter==='all')return true;const a=A(c.callSid);if(callFilter==='checks')return hasChecks(a);if(RESULT[callFilter])return callResult(a,c.status)?.level===callFilter;return c.status===callFilter};   // a result, "has checks", or (a link from a chart) a call status
  let rows=calls().filter(c=>matchCall(c)&&(callCat==='all'||catOf(c)===callCat)&&(!q||`${c.caller} ${c.callSid} ${c.outcome}`.toLowerCase().includes(q)));
  rows=[...rows].sort((x,y)=>{const a=x[sortKey],b=y[sortKey];if(sortKey==='startedAt')return ((parseD(a)||0)-(parseD(b)||0))*sortDir;return ((a>b?1:a<b?-1:0)*sortDir)});
  const pages=Math.max(1,Math.ceil(rows.length/pageSize));page=Math.min(page,pages-1);const shown=rows.slice(page*pageSize,page*pageSize+pageSize);
  const tb=$('#ctb');if(!tb)return;
  tb.innerHTML=shown.length?shown.map((c,i)=>{const a=A(c.callSid);const sid=encodeURIComponent(c.callSid);return `<tr class="click rowin" style="--i:${i}" onclick="openCall('${sid}')"><td>${who(labelOf(c))}</td><td>${esc(c.direction||'—')}</td><td class="num">${fDate(c.startedAt)}</td><td class="num">${fDur(c.durationSeconds)}</td><td>${resultPill(a,c.status)}</td><td>${esc(callResult(a,c.status)?.head||'—')}</td><td>${a.Sentiment?moodDot(a.Sentiment):'—'}</td><td class="act"><button class="btn sm danger" type="button" onclick="event.stopPropagation();deleteCall('${sid}')">${icon('trash')}Delete</button></td></tr>`}).join(''):`<tr><td colspan="8"><div class="empty"><div class="ico t-gray">${icon('search')}</div><b style="color:var(--ink)">No calls match</b></div></td></tr>`;
  const ft=$('#cfoot');if(ft)ft.textContent=`Showing ${rows.length?page*pageSize+1:0}–${Math.min(page*pageSize+pageSize,rows.length)} of ${rows.length}`;
  const prev=$('#prevPage'),next=$('#nextPage');if(prev)prev.disabled=page===0;if(next)next.disabled=page>=pages-1;
}
function drawBreakdown(){
  let rows=calls().filter(c=>{const a=A(c.callSid);return catFilter==='all'||(a.Intent||'unknown')===catFilter});
  const tb=$('#btb');if(!tb)return;
  tb.innerHTML=rows.length?rows.map((c,i)=>{const a=A(c.callSid);const sid=encodeURIComponent(c.callSid);return `<tr class="click rowin" style="--i:${i}" onclick="openCall('${sid}')"><td>${who(nameOf(c),c.direction||'')}</td><td class="num">${fDate(c.startedAt)}</td><td>${nice(a.Intent)}</td><td>${pill(a.Outcome||c.status)}</td><td>${scoreCell(a.AssistantScore)}</td><td class="act"><button class="btn sm danger" type="button" onclick="event.stopPropagation();deleteCall('${sid}')">${icon('trash')}Delete</button></td></tr>`}).join(''):`<tr><td colspan="6"><div class="empty">No calls in this category</div></td></tr>`;
  const ft=$('#bfoot');if(ft)ft.textContent=`Showing ${rows.length} call${rows.length===1?'':'s'}`;
}
function setCallFilter(o){callFilter=o;page=0;$$('#outSeg button').forEach(b=>b.classList.toggle('on',b.getAttribute('onclick')===`setCallFilter('${o}')`));drawCalls()}
async function deleteCall(encSid){
  const sid=decodeURIComponent(encSid);
  if(!confirm('Delete this call and its saved data? This cannot be undone.'))return;
  try{
    const r=await api('/api/dashboard/calls/'+encodeURIComponent(sid),{method:'DELETE'});
    if(r.status===409){toast('This call is still in progress.');return}
    if(r.status===404){toast('That call is already gone.');return}
    if(!r.ok){toast('The call could not be deleted.');return}
    deletedCalls.add(sid);
    if(Array.isArray(data?.calls))data.calls=data.calls.filter(c=>c.callSid!==sid);
    analysis=analysis.filter(a=>(a.CallSid||a.callSid)!==sid);
    delete leadStatus[sid];
    if(Array.isArray(leadBoard)){leadBoard.forEach(c=>{if(Array.isArray(c.requests))c.requests=c.requests.filter(r=>r.callSid!==sid)});leadBoard=leadBoard.filter(c=>(c.requests||[]).length)}
    closeDrawer();
    toast('Call deleted');
    if(current==='calls')drawCalls();
    const refresh=()=>{if(busy){setTimeout(refresh,80);return}load()};
    refresh();
  }catch(err){
    if(err.message!=='auth')toast('The call could not be deleted.');
  }
}
function setCatFilter(k){catFilter=k;render(true)}

// The meetings come from /api/dashboard/meetings (dbo.Meeting): made in the period or set to happen in it. Kinds: demo, meeting, bd_callback.
// Board: Requested (requested, calendar_failed), Scheduled (scheduled, completed), Cancelled (cancelled, no_show).
const MEET_COL={requested:'requested',calendar_failed:'requested',scheduled:'scheduled',completed:'scheduled',cancelled:'cancelled',no_show:'cancelled'};
const MEET_KIND={demo:'Demo',meeting:'Meeting',bd_callback:'Callback'};
function meetCard(m){
  const when=m.startsAt?fDate(m.startsAt):(m.said?`Asked for: ${esc(m.said)}`:'No time yet');
  const sync=m.syncStatus==='synced'?`<span class="pill t-teal">On calendar</span>`:m.syncStatus==='failed'?`<span class="pill t-rose" title="${esc(m.syncError||'')}">Calendar failed</span>`:m.syncStatus==='pending'?`<span class="pill t-amber">Sync pending</span>`:'';
  const state=m.status==='calendar_failed'?' · needs a person':m.status==='completed'?' · completed':m.status==='no_show'?' · no show':'';
  return `<div class="card pad" style="margin:8px 0;padding:12px"><div style="display:flex;justify-content:space-between;gap:8px;align-items:center"><b>${esc(m.person||'Unknown caller')}</b>${sync}</div>
    <div class="muted" style="margin-top:4px">${esc(MEET_KIND[m.kind]||m.kind||'')}${m.organisation?' · '+esc(m.organisation):''}${esc(state)}</div>
    <div style="margin-top:4px">${m.startsAt?esc(when):when}</div>${m.phone?`<div class="muted" style="margin-top:2px">${esc(m.phone)}</div>`:''}</div>`}

function apptPage(){
  const req=insightsData().requestsCaptured||0, known=insightsData().existingCustomers||0;
  const list=meetings.available?meetings.meetings:[], ok=meetings.available, why=esc(meetings.reason||'Meetings not available');
  const kindCount=k=>list.filter(m=>m.kind===k).length, syncCount=s=>list.filter(m=>(m.syncStatus||'none')===s).length;
  const cols=[['requested','Requested','var(--c4)'],['scheduled','Scheduled','var(--brand)'],['cancelled','Cancelled','var(--c5)']];
  const syncs=[['synced','Synced','var(--teal)'],['pending','Pending','var(--amber)'],['failed','Failed','var(--rose)'],['none','Not applicable','var(--gray)']];
  const total=list.length||1;
  return `${phead('Demos and callbacks Nova booked during calls, grouped by status.',`<button class="btn sm primary" type="button" onclick="toast('Appointments are booked by Nova during calls')">${icon('plus')}New</button>`)}
  <div class="kpi-bar g4">
    ${kpi(1,{label:'Total captured',ico:'cal',tone:'t-brand',value:req,foot:'Requests saved in calls'})}
    ${kpi(2,{label:'Demo bookings',ico:'spark',tone:'t-violet',value:ok?kindCount('demo'):null,foot:ok?'Demos booked in this period':why})}
    ${kpi(3,{label:'Callbacks',ico:'phone',tone:'t-teal',value:ok?kindCount('bd_callback'):null,foot:ok?'Callbacks the team owes':why})}
    ${kpi(4,{label:'Known callers',ico:'users',tone:'t-rose',value:known,foot:'Existing customers in range'})}
  </div>
  <section class="card pad rv" style="--i:5;margin-bottom:18px"><div class="chead" style="margin-bottom:12px"><div><h3>Calendar sync health</h3><p>Only demos sync to the calendar; callbacks are tracked here</p></div></div>
    <div class="stack" style="height:14px">${list.length?syncs.map(([k,,c])=>syncCount(k)?`<i style="--w:${(syncCount(k)/total*100).toFixed(1)}%;--c:${c}"></i>`:'').join(''):`<i style="--w:100%;--c:var(--gray)"></i>`}</div>
    <div class="legend" style="margin-top:12px">${syncs.map(([k,l,c])=>`<span style="--c:${c}"><i></i>${l} <b>${syncCount(k)}</b></span>`).join('')}</div></section>
  <div class="board rv" style="--i:6">${cols.map(([k,l,c])=>{const items=list.filter(m=>(MEET_COL[m.status]||'requested')===k);
    return `<div class="col"><div class="colhead" style="--c:${c}"><i></i>${l}<span class="tag">${items.length}</span></div>${items.length?items.map(meetCard).join(''):`<div class="empty">${ok?`No ${l.toLowerCase()} appointments yet`:why}</div>`}</div>`}).join('')}</div>`}

function leadsPage(){
  const R=leadItems();
  const cols=[['new','New','var(--brand)'],['contacted','Contacted','var(--c4)'],['done','Done','var(--teal)']];
  const n=s=>R.filter(r=>r.status===s).length;
  return `${phead('Requests callers saved during calls, and follow-ups the AI reviews flag.',`<button class="btn sm" type="button" onclick="exportCSV()">${icon('down')}Export</button>`)}
  <div class="kpi-bar g3">
    ${kpi(1,{label:'New requests',ico:'inbox',tone:'t-brand',value:n('new'),foot:'Awaiting first contact'})}
    ${kpi(2,{label:'In progress',ico:'phone',tone:'t-amber',value:n('contacted'),foot:'Contacted, not closed'})}
    ${kpi(3,{label:'Closed',ico:'check-c',tone:'t-teal',value:n('done'),foot:R.length?`<b>${Math.round(n('done')/R.length*100)}%</b> close rate`:'No leads yet'})}
  </div>
  <div class="board rv" style="--i:4">${cols.map(([k,l,c])=>{const rows=R.filter(r=>r.status===k);return `<div class="col" data-col="${k}"><div class="colhead" style="--c:${c}"><i></i>${l}<span class="tag">${rows.length}</span></div>${rows.map(leadCard).join('')||`<div class="empty">No cards in ${l.toLowerCase()}</div>`}</div>`}).join('')}</div>`}

function isNeed(a){return a&&(a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1')}

// One RESULT for a call, the same in the list, the drawer, the tiles and the report: did the caller get what they came for, and has somebody something to do. It is not the caller's mood and not
// Nova's score (those have their own place), so a small mistake in a call that went well cannot turn it amber. Done / Follow up / Ended early / No conversation / Problem.
// row: the review's flat row; st: the call's own status; over: what an open call knows better than its row ({quiet}). Null when the call has not been analysed (and did not fail).
const RESULT={done:['Done','p-green'],follow:['Follow up','p-blue'],early:['Ended early','p-gray'],quiet:['No conversation','p-gray'],problem:['Problem','p-red']};
const HEAD_OUT={demo_unconfirmed:'Demo not confirmed',callback_unconfirmed:'Callback not confirmed',demo_booked:'Demo booked',demo_requested:'Demo requested',callback_requested:'Callback requested',transferred_answered:'Passed to the team',transferred_unanswered:'Team not reached',info_given:'Information given',message_taken:'Message taken'};
function callResult(row,st,over){
  const s=String(st||'').toLowerCase(),failed=/fail/.test(s);
  const analysed=!!(row&&(row.Outcome||row.Resolution||row.Summary));
  if(!analysed)return failed?{level:'problem',label:RESULT.problem[0],cls:RESULT.problem[1],head:'The call did not connect',note:''}:null;
  let o=String(row.Outcome||'').toLowerCase();
  const i=String(row.Intent||'').toLowerCase(),res=String(row.Resolution||'').toLowerCase(),sent=String(row.Sentiment||'').toLowerCase();
  const quiet=over&&over.quiet!=null?over.quiet:(res==='unknown'&&sent==='unknown');
  // CROSS-CHECK with what the system itself recorded (not what the AI wrote): a demo booked or a callback requested needs a saved request, and a call passed to the team needs a completed transfer.
  // When they disagree the call is a Follow up and says so (note); a missing fact (an older review) is trusted.
  let note='';
  if(o==='demo_booked'&&row.RequestSaved===false){note='The review says a demo was booked, but no request was saved.';o='demo_unconfirmed'}
  else if(o==='callback_requested'&&row.RequestSaved===false){note='The review says a callback was requested, but no request was saved.';o='callback_unconfirmed'}
  else if(o==='transferred_answered'&&row.TransferOutcome&&String(row.TransferOutcome).toLowerCase()!=='completed'){note=`The review says the team answered, but the transfer ended "${row.TransferOutcome}".`;o='transferred_unanswered'}
  // only a call that broke is a Problem; the AI's own outcome "failed" (it uses it for a caller who simply left, too) never is
  let level;
  if(failed)level='problem';
  else if(quiet)level='quiet';
  else if(note||isNeed(row)||res==='partly')level='follow';
  else if(res==='not_resolved')level=o==='abandoned'||o==='failed'?'early':'follow';
  else if(res==='resolved')level='done';
  else level=HEAD_OUT[o]?'done':'early';
  // the headline: fixed words from the result, the intent and the outcome (never the AI's own wording, never a mistake)
  let head;
  if(level==='quiet')head='Caller said nothing';
  else if(level==='problem')head='The call did not connect';
  else if(i==='book_demo'&&!/^(demo_booked|demo_requested|demo_unconfirmed)$/.test(o)&&level!=='done')head=level==='follow'?'Demo not booked yet':'Caller left before booking';
  else if(o==='info_given'&&level==='follow')head='Information partly given';
  else if(o==='abandoned'||(!HEAD_OUT[o]&&level==='early'))head=/project|quote/.test(i)?'Caller left before an answer':'Caller left early';
  else head=HEAD_OUT[o]||(level==='follow'?'Follow-up needed':'Call handled');
  return {level,label:RESULT[level][0],cls:RESULT[level][1],head,note};
}
const resultPill=(row,st)=>{const r=callResult(row,st);return r?`<span class="pill ${r.cls}">${r.label}</span>`:pill(st)};
const isFollow=a=>callResult(a)?.level==='follow';
const followN=rows=>rows.filter(isFollow).length;
// has the review found something to look at (the Checks tab)
const hasChecks=a=>['AssistantIssues','FactConflicts','RecognitionFlags','UnansweredQuestions','Risks','SensitiveData'].some(k=>+a?.[k]>0);
// the caller's mood: a quiet dot and a word, never a warning colour
const MOOD={positive:['Positive','var(--teal)'],neutral:['Neutral','var(--gray)'],negative:['Negative','var(--rose)'],mixed:['Mixed','var(--gray)']};
function moodDot(sentiment){const m=MOOD[String(sentiment||'').toLowerCase()]||['Unknown','var(--line-2)'];return `<span class="mood"><i style="background:${m[1]}"></i>${m[0]}</span>`}
window.callResult=callResult;window.moodDot=moodDot;
function insightFlags(){const items=[];
  analysis.forEach(a=>{const c=calls().find(x=>x.callSid===a.CallSid),nm=labelOf(c);
    const add=(kind,n,sev,text)=>{if(+n>0)items.push({Kind:kind,Text:text||`${n} detected`,Severity:sev,CallSid:a.CallSid,name:nm})};
    add('commitment',a.Commitments,'medium',`${a.Commitments} commitment${+a.Commitments===1?'':'s'} detected`);
    add('unanswered_question',a.UnansweredQuestions,'medium',`${a.UnansweredQuestions} unanswered question${+a.UnansweredQuestions===1?'':'s'}`);
    add('assistant_issue',a.AssistantIssues,'low',`${a.AssistantIssues} assistant issue${+a.AssistantIssues===1?'':'s'}`);
    add('recognition_flag',a.RecognitionFlags,'low',`${a.RecognitionFlags} recognition flag${+a.RecognitionFlags===1?'':'s'}`);
    add('fact_conflict',a.FactConflicts,'medium',`${a.FactConflicts} fact conflict${+a.FactConflicts===1?'':'s'}`);
    if(isNeed(a))items.push({Kind:'assistant_issue',Text:a.NeedsHumanReason||'Needs human follow-up',Severity:'medium',CallSid:a.CallSid,name:nm});
  });return items}
function setOutFilter(v){outFilter=v;render(true)}
function setSevFilter(v){sevFilter=v;render(true)}

const OMIX={info_given:'var(--om-info)',demo_booked:'var(--om-booked)',demo_requested:'var(--om-requested)',message_taken:'var(--om-message)',callback_requested:'var(--om-callback)',abandoned:'var(--om-abandoned)'};
function outcomeMix(rows){
  const segs=(rows||[]).filter(x=>+x.v>0).map(x=>({l:x.l,v:+x.v,c:OMIX[x.k]||'var(--gray)'}));
  const total=segs.reduce((s,x)=>s+x.v,0);
  if(!total)return '<div class="empty">No data</div>';
  const R=74,C=2*Math.PI*R,GAP=3;
  let offset=0;
  const arcs=segs.map((d,i)=>{const len=d.v/total*C,dash=`${Math.max(len-GAP,1)} ${C}`,off=-offset;offset+=len;
    return `<circle class="omix-seg" cx="100" cy="100" r="${R}" stroke="${d.c}" tabindex="0" stroke-dasharray="${dash}" stroke-dashoffset="${off}" aria-label="${esc(d.l)}: ${d.v} calls, ${Math.round(d.v/total*100)}%" onmouseenter="omixOn(${i})" onmouseleave="omixOff()" onfocus="omixOn(${i})" onblur="omixOff()"></circle>`}).join('');
  window.__omix=segs.map(d=>({l:d.l,n:d.v,pct:Math.round(d.v/total*100)}));
  window.__omixTotal=total;
  const items=segs.map((d,i)=>`<li tabindex="0" onmouseenter="omixOn(${i})" onmouseleave="omixOff()" onfocus="omixOn(${i})" onblur="omixOff()"><span class="dot" style="background:${d.c}"></span><span class="name">${esc(d.l)}</span><span class="cnt">${d.v}</span><span class="pct">${Math.round(d.v/total*100)}%</span></li>`).join('');
  return `<div class="omix" id="omix"><svg viewBox="0 0 200 200" role="img" aria-label="Outcome mix donut chart">${arcs}</svg><div class="omix-ctr"><div class="big" id="omixBig">${total}</div><div class="lbl" id="omixLbl">calls reviewed</div></div></div><ul class="omix-leg">${items}</ul><div class="omix-note">Percentages are share of reviewed calls. Colors stay the same for each outcome.</div>`}
function omixOn(i){const wrap=byId('omix');if(!wrap)return;const d=window.__omix?.[i];wrap.classList.add('dim');
  wrap.querySelectorAll('.omix-seg').forEach((el,n)=>el.classList.toggle('on',n===i));
  wrap.parentElement?.querySelectorAll('.omix-leg li').forEach((el,n)=>el.classList.toggle('on',n===i));
  const big=byId('omixBig'),lbl=byId('omixLbl');if(d&&big&&lbl){big.textContent=d.pct+'%';big.style.fontSize=d.pct>=100?'40px':'';lbl.textContent=`${d.l} · ${d.n} call${d.n>1?'s':''}`}}
function omixOff(){const wrap=byId('omix');if(!wrap)return;wrap.classList.remove('dim');
  wrap.querySelectorAll('.omix-seg').forEach(el=>el.classList.remove('on'));
  wrap.parentElement?.querySelectorAll('.omix-leg li').forEach(el=>el.classList.remove('on'));
  const big=byId('omixBig'),lbl=byId('omixLbl');if(big&&lbl){big.style.fontSize='';big.textContent=window.__omixTotal;lbl.textContent='calls reviewed'}}
function analyticsPage(){
  const an=analysis;
  if(!an.length)return `${phead('How well Nova understands callers and how each conversation ends.')}${unavailableCard('No reviews yet','Post-call analysis has no rows for this date range (or reviews are not configured). Completed calls can still be opened from Call history.')}`;
  const outSegs=Object.entries(countBy(an,a=>a.Outcome||'unknown')).sort((a,b)=>b[1]-a[1]).map(([k,v])=>({k,l:oMeta(k)[0],v}));
  const pri=countBy(an,a=>a.LeadPriority||'unknown');
  const LO=30,HI=100,X=v=>((Math.max(LO,Math.min(HI,+v||0))-LO)/(HI-LO)*100).toFixed(2);
  const pts=[...an].sort((p,q)=>(+q.AssistantScore||0)-(+p.AssistantScore||0)).map((a,i)=>{const c=calls().find(x=>x.callSid===a.CallSid),cs=+a.CallerScore||0,as=+a.AssistantScore||0,lo=Math.min(cs,as),hi=Math.max(cs,as),gap=as-cs,low=as<70;
    return `<div class="db" style="--i:${i}" onclick="openCall('${encodeURIComponent(a.CallSid)}')" data-tip="<b>${esc(labelOf(c))}</b> · ${oMeta(a.Outcome)[0]}<br>Assistant ${as} · Caller ${cs}"><div class="dbn"><b>${esc(labelOf(c))}</b><small>${oMeta(a.Outcome)[0]}</small></div><div class="dbt"><span class="dbz" style="left:${X(85)}%"></span><span class="dbl" style="left:${X(lo)}%;width:${Math.max(0,X(hi)-X(lo))}%"></span><span class="dbc" style="left:${X(cs)}%"></span><span class="dba${low?' low':''}" style="left:${X(as)}%"></span></div><b class="dbv num${low?' low':''}">${as||'—'}</b><span class="dbg num">${gap>0?'+':''}${gap}</span></div>`}).join('');
  return `${phead('How well Nova understands callers and how each conversation ends.')}
  <div class="kpi-bar g4">
    ${kpi(1,{label:'Reviewed calls',ico:'spark',tone:'t-brand',value:an.length,foot:`Prompt <b>${esc(an[0]?.PromptVersion||'—')}</b>`})}
    ${kpi(2,{label:'Assistant score',ico:'cpu',tone:'t-violet',value:avg(an,a=>a.AssistantScore),suffix:'/100',foot:'Mean across reviews'})}
    ${kpi(3,{label:'Outcome score',ico:'flag',tone:'t-teal',value:avg(an,a=>a.OutcomeScore),suffix:'/100',foot:'Did the caller get what they needed?'})}
    ${kpi(4,{label:'Issue flags',ico:'alert',tone:'t-amber',value:sum(an,a=>(+a.AssistantIssues||0)+(+a.FactConflicts||0)+(+a.RecognitionFlags||0)+(+a.Commitments||0)+(+a.UnansweredQuestions||0)),foot:`<b>${followN(an)}</b> to follow up`})}
  </div>
  <div class="grid g-21">
    <section class="card pad rv" style="--i:5"><div class="chead"><div><h3>Assistant vs caller score</h3><p>Each row is a call, sorted by assistant score. A long line means the two scores disagree.</p></div><div class="legend" style="margin:0"><span><i class="lg-a"></i>Assistant</span><span><i class="lg-c"></i>Caller</span></div></div>
      <div class="dbwrap"><div class="dbhead"><span></span><div class="dbax">${[30,50,70,85,100].map(v=>`<span style="left:${X(v)}%">${v}</span>`).join('')}</div><span class="dbh">Score</span><span class="dbh">Gap</span></div>${pts}</div>
      <div class="legend" style="margin-top:12px;color:var(--muted)"><span><i style="background:color-mix(in srgb,var(--teal) 25%,transparent)"></i>85+ is a strong call</span><span><i style="background:var(--rose)"></i>Assistant score below 70</span><span style="margin-left:auto">Click a row to open the call</span></div></section>
    <section class="card pad rv" style="--i:6"><div class="chead"><div><h3>Outcome mix</h3><p>How each call ended · hover a row or a ring segment</p></div></div>${outcomeMix(outSegs)}</section>
  </div>
  <div class="grid g3">
    <section class="card pad rv" style="--i:7"><div class="chead"><div><h3>Caller intent</h3><p>Why people called</p></div></div>${hbars(Object.entries(countBy(an,a=>a.Intent||'unknown')).sort((a,b)=>b[1]-a[1]).map(([k,v],i)=>({l:nice(k),v,c:catColor(i)})))}</section>
    <section class="card pad rv" style="--i:8"><div class="chead"><div><h3>Lead priority</h3><p>Commercial value assessed by AI</p></div></div>${hbars(['high','medium','low','unknown'].filter(k=>pri[k]).map(k=>({l:nice(k),v:pri[k],c:{high:'var(--c1)',medium:'var(--c2)',low:'var(--c3)',unknown:'var(--c5)'}[k]})))}</section>
    <section class="card pad rv" style="--i:9"><div class="chead"><div><h3>Talk dynamics</h3><p>Averages from call analytics</p></div></div>${hbars([
      {l:'Assistant talk share',v:avg(an,a=>a.AssistantTalkPct),fv:avg(an,a=>a.AssistantTalkPct).toFixed(0)+'%',c:'var(--c1)'},
      {l:'Silence',v:avg(an,a=>a.SilencePct),fv:avg(an,a=>a.SilencePct).toFixed(0)+'%',c:'var(--c4)'},
      {l:'Longest gap',v:avg(an,a=>a.LongestGapSeconds),fv:avg(an,a=>a.LongestGapSeconds).toFixed(1)+'s',c:'var(--c2)'},
      {l:'Median response',v:avg(an,a=>a.MedianResponseSeconds),fv:avg(an,a=>a.MedianResponseSeconds).toFixed(1)+'s',c:'var(--c3)'}
    ])}</section>
  </div>`}

function insightsPage(){
  const I=insightFlags();
  const kinds=countBy(I,i=>i.Kind);
  const kc={unanswered_question:['msg','t-amber'],commitment:['check-c','t-teal'],recognition_flag:['headset','t-violet'],assistant_issue:['alert','t-rose'],fact_conflict:['flag','t-amber']};
  const foot={commitment:'Promises to follow through',unanswered_question:'Knowledge gaps to fill',assistant_issue:'Agent behaviour to tune',recognition_flag:'Speech recognition doubts',fact_conflict:'Conflicting facts to review'};
  const an=analysis.filter(a=>outFilter==='all'||isFollow(a));
  const kindEntries=Object.keys(kc).map(k=>[k,kinds[k]||0]);
  return `${phead('AI summaries of each call, plus the promises Nova made and the moments it struggled.')}
  <div class="kpi-bar g4">${kindEntries.slice(0,4).map(([k,v],i)=>kpi(i+1,{label:nice(k),ico:(kc[k]||['flag'])[0],tone:(kc[k]||[0,'t-gray'])[1],value:v,foot:foot[k]||''})).join('')}</div>
  <div class="grid g2">
    <section class="card pad rv" style="--i:5"><div class="chead"><div><h3>Call summaries</h3><p>Written by the post-call reviewer</p></div><div class="seg">${['all','needs'].map(o=>`<button type="button" class="${outFilter===o?'on':''}" onclick="setOutFilter('${o}')">${o==='all'?'All':'Follow up'}</button>`).join('')}</div></div>
      <div class="feed">${an.length?an.map(a=>{const c=calls().find(x=>x.callSid===a.CallSid);const nm=labelOf(c);return `<div class="fi" style="cursor:pointer" onclick="openCall('${encodeURIComponent(a.CallSid)}')"><div class="av" style="background:${avColor(nm)};color:#fff;width:34px;height:34px;border-radius:50%;display:grid;place-items:center;font-size:12px;font-weight:700;flex:none">${initials(nm)}</div><div style="min-width:0"><b>${esc(nm)} <span style="font-weight:500;color:var(--muted)">· ${nice(a.Intent)}</span></b><small>${esc(a.Summary||'No summary')}</small><div style="margin-top:8px;display:flex;gap:6px;flex-wrap:wrap">${resultPill(a)}<span style="color:var(--ink-2);font-size:var(--fs-sub)">${esc(callResult(a)?.head||'')}</span></div></div><div class="when num">${fTime(c?.startedAt||a.StartedAt)}</div></div>`}).join(''):'<div class="empty">No summaries in this filter</div>'}</div></section>
    <section class="card pad rv" style="--i:6"><div class="chead"><div><h3>Flags &amp; commitments</h3><p>${I.length} items detected in reviews</p></div><div class="seg">${['all','medium','low'].map(o=>`<button type="button" class="${sevFilter===o?'on':''}" onclick="setSevFilter('${o}')">${o==='all'?'All':nice(o)}</button>`).join('')}</div></div>
      <div class="feed">${I.filter(i=>sevFilter==='all'||i.Severity===sevFilter).map(i=>{const k=kc[i.Kind]||['flag','t-gray'];return `<div class="fi" style="cursor:pointer" onclick="openCall('${encodeURIComponent(i.CallSid)}')"><div class="ico ${k[1]}">${icon(k[0])}</div><div style="min-width:0"><b>${nice(i.Kind)}</b><small>${esc(i.Text)}</small><small style="margin-top:6px">${esc(i.name)}</small></div><div class="when">${pill(i.Severity||'info')}</div></div>`}).join('')||'<div class="empty">No flags at this severity</div>'}</div></section>
  </div>`}

function perfPage(){
  const list=calls();
  const sorted=[...list].sort((a,b)=>((parseD(a.startedAt)||0)-(parseD(b.startedAt)||0)));
  const rows=sorted.map(c=>({c,a:A(c.callSid)}));
  const fa=rows.map(x=>+x.a.AverageFirstAudioMs||0), mx=rows.map(x=>+x.a.SlowestFirstAudioMs||+x.a.AverageFirstAudioMs||0);
  const costs=rows.map(x=>+x.a.ReviewCostUsd||0);
  const topLat=Math.max(...mx,1)*1.1, topCost=Math.max(...costs,0.001)*1.15;
  const line=(arr,ceiling)=>arr.length<2?'':arr.map((v,i)=>`${i===0?'M':'L'}${(i/(arr.length-1)*100).toFixed(2)},${(100-(+v||0)/ceiling*100).toFixed(2)}`).join(' ');
  const costPts=costs.map((t,i)=>[i/(Math.max(costs.length-1,1))*100,100-t/topCost*100]);
  const costLn=costPts.map((q,i)=>`${i?'L':'M'}${q[0].toFixed(2)},${q[1].toFixed(2)}`).join(' ');
  return `${phead('Latency the caller feels, model usage behind it, and what each review costs.')}
  <div class="kpi-bar g4">
    ${kpi(1,{label:'Avg first audio',ico:'zap',tone:'t-brand',value:avg(analysis,a=>a.AverageFirstAudioMs),suffix:' ms',foot:`Peak <b>${mx.length?Math.round(Math.max(...mx)):'—'} ms</b>`})}
    ${kpi(2,{label:'Avg duration',ico:'clock',tone:'t-violet',value:kpis().avgDurationSeconds,fmt:'dur',foot:'Recorded calls in range'})}
    ${kpi(3,{label:'Turns',ico:'loop',tone:'t-teal',value:sum(list,x=>x.turns),foot:`Across <b>${list.length}</b> listed calls`})}
    ${kpi(4,{label:'Review spend',ico:'dollar',tone:'t-amber',value:sum(analysis,a=>a.ReviewCostUsd),fmt:'money',foot:'Post-call analysis cost'})}
  </div>
  <div class="grid g2">
    <section class="card pad rv" style="--i:5"><div class="chead"><div><h3>Time to first audio</h3><p>Average vs peak per call, in call order</p></div><div class="legend" style="margin:0"><span style="--c:var(--c1)"><i></i>Average</span><span style="--c:var(--c3)"><i></i>Peak</span></div></div>
      ${rows.length?`<svg class="lc" viewBox="0 0 100 100" preserveAspectRatio="none">${[25,50,75].map(y=>`<line x1="0" x2="100" y1="${y}" y2="${y}" stroke="var(--line)" stroke-dasharray="2 2" vector-effect="non-scaling-stroke"/>`).join('')}<path class="ln" d="${line(mx,topLat)}" stroke="var(--c3)"/><path class="ln" d="${line(fa,topLat)}" stroke="var(--c1)"/></svg>
      <div style="display:flex;justify-content:space-between;font-size:var(--fs-sub);color:var(--muted);margin-top:8px;gap:4px;overflow:hidden">${sorted.slice(0,8).map(c=>`<span>${fTime(c.startedAt)}</span>`).join('')}</div>`:'<div class="empty">No latency samples yet</div>'}</section>
    <section class="card pad rv" style="--i:6"><div class="chead"><div><h3>Review cost per call</h3><p>Estimated analysis cost in call order — click a point</p></div><span class="tag">Total ${fMoney(sum(analysis,a=>a.ReviewCostUsd),3)}</span></div>
      ${rows.length?`<div class="areac"><svg class="lc" viewBox="0 0 100 100" preserveAspectRatio="none"><defs><linearGradient id="costg" x1="0" x2="0" y1="0" y2="1"><stop offset="0" stop-color="var(--brand)" stop-opacity=".22"/><stop offset="1" stop-color="var(--brand)" stop-opacity="0"/></linearGradient></defs>${[25,50,75].map(y=>`<line x1="0" x2="100" y1="${y}" y2="${y}" stroke="var(--line)" stroke-dasharray="2 2" vector-effect="non-scaling-stroke"/>`).join('')}<path d="${costLn} L100,100 L0,100Z" fill="url(#costg)"/><path class="ln" d="${costLn}" stroke="var(--c1)"/></svg>
        ${costPts.map((q,i)=>{const c=sorted[i];return `<button type="button" class="adot" style="left:${q[0]}%;top:${q[1]}%;--i:${i}" onclick="openCall('${encodeURIComponent(c.callSid)}')" aria-label="Open ${esc(nameOf(c))}" data-tip="<b>${esc(nameOf(c))}</b><br>Review ${fMoney(costs[i])}"></button>`}).join('')}</div>
        <div class="pstats"><div><span><i style="background:var(--c1)"></i>Reviews</span><b class="num">${analysis.length}</b><small>analysed calls</small></div><div><span><i style="background:var(--c2)"></i>Avg cost</span><b class="num">${fMoney(avg(analysis,a=>a.ReviewCostUsd),3)}</b><small>per review</small></div><div><span><i style="background:var(--c3)"></i>First audio</span><b class="num">${Math.round(avg(analysis,a=>a.AverageFirstAudioMs)||0)} ms</b><small>mean</small></div><div><span><i style="background:var(--c4)"></i>Peak audio</span><b class="num">${mx.length?Math.round(Math.max(...mx)):0} ms</b><small>slowest</small></div></div>`:'<div class="empty">No cost samples yet</div>'}</section>
  </div>
  <section class="card rv" style="--i:7"><div class="tools"><div><h3>Per-call breakdown</h3><small>From call history and analysis</small></div></div>
    <div class="tw"><table><thead><tr><th>Caller</th><th>Duration</th><th>Turns</th><th>First audio</th><th>Peak audio</th><th>Assistant</th><th>Review cost</th></tr></thead><tbody>
      ${rows.slice(0,50).map((x,i)=>`<tr class="click rowin" style="--i:${i}" onclick="openCall('${encodeURIComponent(x.c.callSid)}')"><td>${who(nameOf(x.c),fTime(x.c.startedAt))}</td><td class="num">${fDur(x.c.durationSeconds)}</td><td class="num">${x.c.turns??'—'}</td><td class="num">${x.a.AverageFirstAudioMs!=null?Math.round(+x.a.AverageFirstAudioMs)+' ms':'—'}</td><td class="num">${x.a.SlowestFirstAudioMs!=null?Math.round(+x.a.SlowestFirstAudioMs)+' ms':'—'}</td><td>${scoreCell(x.a.AssistantScore)}</td><td class="num">${x.a.ReviewCostUsd!=null?fMoney(x.a.ReviewCostUsd):'—'}</td></tr>`).join('')||`<tr><td colspan="7"><div class="empty">No calls</div></td></tr>`}
    </tbody></table></div></section>`}

const SDCOL={done:'var(--sd-done)',not_queued:'var(--sd-notq)',skipped:'var(--sd-skip)',failed:'var(--rose)',pending:'var(--brand)',running:'var(--brand)',waiting:'var(--brand)',unknown:'var(--gray)'};
const SDORDER=['done','not_queued','skipped','pending','running','waiting','failed','unknown'];
function stageDonut(rows,id){
  const counts=countBy(rows,j=>j.Status);
  const keys=SDORDER.filter(k=>counts[k]).concat(Object.keys(counts).filter(k=>!SDORDER.includes(k)&&counts[k]));
  const segs=keys.map(k=>({l:nice(k),v:counts[k],c:SDCOL[k]||'var(--gray)'}));
  const total=segs.reduce((s,x)=>s+x.v,0);
  if(!total)return '<div class="empty">No data</div>';
  const R=66,C=2*Math.PI*R,GAP=3;
  let off=0;
  const arcs=segs.map((d,i)=>{const len=d.v/total*C,dash=`${Math.max(len-GAP,.5)} ${C}`,o=-off;off+=len;const p=Math.round(d.v/total*100);
    return `<circle class="sd-seg" cx="85" cy="85" r="${R}" stroke="${d.c}" tabindex="0" stroke-dasharray="${dash}" stroke-dashoffset="${o}" aria-label="${esc(d.l)}: ${d.v} jobs, ${p}%" onmouseenter="sdOn('${id}',${i})" onmouseleave="sdOff('${id}')" onfocus="sdOn('${id}',${i})" onblur="sdOff('${id}')"></circle>`}).join('');
  window.__sd=window.__sd||{};
  window.__sd[id]={total,segs:segs.map(d=>({l:d.l,p:Math.round(d.v/total*100)}))};
  const items=segs.map((d,i)=>{const p=Math.round(d.v/total*100);return `<li tabindex="0" onmouseenter="sdOn('${id}',${i})" onmouseleave="sdOff('${id}')" onfocus="sdOn('${id}',${i})" onblur="sdOff('${id}')"><span class="dot" style="background:${d.c}"></span><span class="name">${esc(d.l)}</span><span class="cnt">${d.v}</span><span class="pct">${p}%</span></li>`}).join('');
  return `<div class="sd" id="${id}"><svg viewBox="0 0 170 170" role="img" aria-label="Job status">${arcs}</svg><div class="sd-ctr"><div class="b" id="${id}b">${total}</div><div class="l" id="${id}l">jobs</div></div></div><ul class="sd-leg">${items}</ul>`}
function sdOn(id,i){const wrap=byId(id),pack=window.__sd&&window.__sd[id];if(!wrap||!pack)return;const d=pack.segs[i];wrap.classList.add('dim');
  wrap.querySelectorAll('.sd-seg').forEach((el,n)=>el.classList.toggle('on',n===i));
  wrap.parentElement?.querySelectorAll('.sd-leg li').forEach((el,n)=>el.classList.toggle('on',n===i));
  const b=byId(id+'b'),l=byId(id+'l');if(d&&b&&l){b.textContent=d.p+'%';b.style.fontSize=d.p>=100?'24px':'';l.textContent=d.l}}
function sdOff(id){const wrap=byId(id),pack=window.__sd&&window.__sd[id];if(!wrap||!pack)return;wrap.classList.remove('dim');
  wrap.querySelectorAll('.sd-seg').forEach(el=>el.classList.remove('on'));
  wrap.parentElement?.querySelectorAll('.sd-leg li').forEach(el=>el.classList.remove('on'));
  const b=byId(id+'b'),l=byId(id+'l');if(b&&l){b.style.fontSize='';b.textContent=pack.total;l.textContent='jobs'}}
function jobsPage(){
  // the whole-call recording stage is in the chain only while Agent:Recording:WholeCall is on: show it when the period has jobs at it
  const stages=['inputs',...(jobs.jobs.some(j=>j.stage==='whole_recording')?['whole_recording']:[]),'second_transcript','analysis'];
  const sic={inputs:'file',whole_recording:'phone',second_transcript:'msg',analysis:'spark'};
  const sTone=['t-brand','t-violet','t-teal','t-amber'];
  const doneN=analysis.length, need=followN(analysis);
  const reviewed=new Set(analysis.map(a=>a.CallSid));
  const callList=calls();
  // each call's job at each stage as dbo.PostCallJob has it; a call with no job at a stage was never queued for it (not "pending")
  const byJob=new Map(jobs.jobs.map(j=>[j.callSid+'|'+j.stage,j]));
  const stageRows=jobs.available
    ?Object.fromEntries(stages.map(s=>[s,callList.map(c=>({CallSid:c.callSid,Status:byJob.get(c.callSid+'|'+s)?.status||'not_queued'}))]))
    :{inputs:callList.map(c=>({CallSid:c.callSid,Status:'unknown'})),second_transcript:callList.map(c=>({CallSid:c.callSid,Status:'unknown'})),
      analysis:callList.map(c=>({CallSid:c.callSid,Status:reviewed.has(c.callSid)?'done':'unknown'}))};
  return `${phead('After every call Nova gathers inputs, re-transcribes, then runs AI analysis. Watch each stage here.')}
  <div class="stages rv" style="--i:1;margin-bottom:18px;--cols:${stages.map(()=>'1fr').join(' auto ')}">${stages.map((s,i)=>{const rows=stageRows[s]||[];
    return `${i?`<div class="arrow"><div class="flow"></div></div>`:''}<div class="card stage"><div style="display:flex;justify-content:space-between;align-items:center"><div class="ico ${sTone[i%sTone.length]}">${icon(sic[s])}</div><span class="tag">Stage ${i+1}</span></div><h4>${nice(s)}</h4><p style="margin:0 0 14px;font-size:var(--fs-sub);color:var(--muted)">Status of each job at this stage</p>${stageDonut(rows,'sd'+i)}</div>`}).join('')}</div>
  <section class="card rv" style="--i:2"><div class="tools"><div><h3>Analysis queue</h3><small>${doneN} of ${Math.max(callList.length,doneN)} reviewed · ${need} to follow up</small></div></div>
    <div class="tw"><table><thead><tr><th>Caller</th><th>Intent</th><th>Stage</th><th>Outcome</th><th>Assistant</th><th>Status</th></tr></thead><tbody>
      ${analysis.slice(0,50).map((a,i)=>{const c=calls().find(x=>x.callSid===a.CallSid);return `<tr class="click rowin" style="--i:${i}" onclick="openCall('${encodeURIComponent(a.CallSid)}')"><td>${who(labelOf(c),fDate(c?.startedAt||a.StartedAt))}</td><td>${nice(a.Intent)}</td><td>Analysis</td><td>${pill(a.Outcome)}</td><td>${scoreCell(a.AssistantScore)}</td><td>${resultPill(a)}</td></tr>`}).join('')||`<tr><td colspan="6"><div class="empty">No post-call reviews in this range — open a call to run analysis.</div></td></tr>`}
    </tbody></table></div></section>`}

// The flow that plays the keypad menu (the front desk): its keys are what a caller can choose, so the Knowledge page lists them, not every flow file
const menuFlow=()=>flows.find(f=>(f.menu?.options||[]).length);
// One card per menu key, built from the flow's menu: a key that opens a flow shows that flow's title and description, a key that passes the call to a person says so
function menuCards(){
  const opts=menuFlow().menu.options;
  const cap=s=>s?s[0].toUpperCase()+s.slice(1):s;
  return `<div class="facts">${opts.map((o,i)=>{
    const key=o.key??o.Key, label=o.label||o.Label||'', transfer=o.transfer||o.Transfer, say=o.say||o.Say||'';
    const target=flows.find(f=>(f.name||f.Name)===(o.flow||o.Flow));
    const name=target?flowTitle(target):cap(label);
    const desc=target?(target.description||''):transfer?`${say} If nobody picks up, Nova takes the caller's details so the team can call back.`.trim():say||cap(label);
    return `<div class="card fact rv" style="--i:${i+2}"><div style="display:flex;justify-content:space-between;align-items:center"><div class="ico ${['t-brand','t-violet','t-teal','t-amber','t-sky','t-rose'][i%6]}">${icon(transfer?'phone':'book')}</div><span class="tag">Press ${esc(key)}</span></div><h4>${esc(name)}</h4><p>${esc(desc)}</p></div>`}).join('')}</div>`}

function knowledgePage(){
  const list=flows;
  const menu=menuFlow();
  let body='';
  if(menu)body=menuCards();
  else body=list.length?`<div class="facts">${list.map((f,i)=>{const name=flowTitle(f);const desc=f.description||f.Description||'Voice conversation flow';const persona=f.persona||f.Persona||'';const voice=f.voice||'';return `<div class="card fact rv" style="--i:${i+2}"><div class="ico ${['t-brand','t-violet','t-teal','t-amber','t-sky','t-rose'][i%6]}">${icon('book')}</div><h4>${esc(name)}</h4><p>${esc(desc)}</p><div class="meta" style="margin-top:10px;display:flex;gap:8px;flex-wrap:wrap;font-size:var(--fs-sub);color:var(--muted)">${persona?`<span>${icon('users')}${esc(persona)}</span>`:''}${voice?`<span>${icon('msg')}${esc(voice)}</span>`:''}</div></div>`}).join('')}</div>`:unavailableCard('No flows loaded','Flow definitions appear here from /api/setup/flows when the agent is configured.');
  return `${phead('What a caller can choose on the keypad.',`<a class="btn sm primary" href="/phone">${icon('phone')}Web phone</a>`)}
  ${body}`}

// The operators from dbo.AppUser (/api/dashboard/users). Adding one is a database step for now (Data/sql/09-app-users.sql): no Invite button until it works.
function adminPage(){
  const list=users.users||[], active=list.filter(u=>u.active).length;
  const rows=list.map(u=>{const me=session.displayName&&(u.displayName===session.displayName||u.userName===session.displayName);
    return `<tr><td>${who(u.displayName||u.userName,u.email||'')}</td><td class="mono">${esc(u.userName)}</td><td>${u.active?pill('active'):pill('inactive')}</td><td>${u.lastLoginUtc?fDate(u.lastLoginUtc):'Never'}</td><td>${me?`<button class="btn sm js-logout" type="button">Sign out</button>`:''}</td></tr>`}).join('');
  return `${phead('People who can sign in to the Nova console.','')}
  <div class="kpi-bar g3">${kpi(1,{label:'Users',ico:'users',tone:'t-brand',value:users.available?list.length:null,foot:users.available?'Console accounts':'The operators could not be read'})}${kpi(2,{label:'Active',ico:'check-c',tone:'t-teal',value:users.available?active:null,foot:'Allowed to sign in'})}${kpi(3,{label:'Web phone',ico:'phone',tone:'t-violet',value:null,foot:'<a class="link" href="/phone">Open phone</a>'})}</div>
  <section class="card rv" style="--i:4"><div class="tools"><div><h3>Members</h3><small>Everyone with a console account</small></div><button class="btn sm js-logout" type="button">Sign out</button></div>
    <div class="tw"><table><thead><tr><th>User</th><th>Username</th><th>Access</th><th>Last sign-in</th><th></th></tr></thead><tbody>
      ${rows||`<tr><td colspan="5"><div class="empty">${users.available?'No operators yet':'The operators could not be read'}</div></td></tr>`}
    </tbody></table></div></section>`}

/* ================= Drawer ================= */
// What the Overview says about the recording: the whole call (who is heard, in order, and how long) when Twilio's recording is kept, else what our own recording lacks
function recFact(c){
  if(!c.recording)return '—';
  const who={assistant:c.persona||'Assistant',person:'team member'};
  const order=(c.segments||[]).filter(s=>s.who!=='ringing').map(s=>who[s.who]||s.who).filter((n,i,a)=>i===0||n!==a[i-1]);
  const secs=Number(c.recordingSeconds)||0, len=secs?` · ${Math.floor(secs/60)}:${String(Math.round(secs)%60).padStart(2,'0')}`:'';
  if(c.recordingKind==='whole')return `Full call${order.length>1?` (${order.join(' · ')})`:''}${len}`;
  if(c.transfer&&c.transfer.outcome==='completed')return 'Without the team member’s part';
  if(c.wholeRecordingStatus==='missing'||c.wholeRecordingStatus==='failed')return 'Agent and caller only';
  return 'Available';
}
async function openCall(encSid){
  const sid=decodeURIComponent(encSid);
  try{
    const r=await api('/api/dashboard/calls/'+encodeURIComponent(sid));
    if(!r.ok)throw new Error();
    const c=await r.json();
    const a=A(sid);
    const n=c.caller||'Unknown caller';
    // a recognised caller's name takes the place of the "Known caller" badge (and gives the avatar its initials); the status is only in its badge, not repeated as text
    const person=c.callerName||'';
    const knownBadge=c.known?`<span class="pill p-green" title="Known caller">${esc(person||'Known caller')}</span>`:'';
    // one section: a heading (none when the tab already says it) and its content; the entrance delay starts again in every tab
    let k=0;const S=(t,h)=>`<div class="dsec" style="--i:${k++}">${t?`<h4>${t}</h4>`:''}${h}</div>`;
    const panel=(id,items)=>{k=0;return `<div class="dpanel" id="dp-${id}" role="tabpanel" aria-labelledby="dt-${id}"${id==='overview'?'':' hidden'}>${items()}</div>`};
    const lines=c.transcript?.length||0;
    // the recording plays from the player under the header (analysis-panel.js), so there is no Recording tab
    const tabs=[['overview','Overview',''],['convo','Conversation',lines?String(lines):''],['analysis','AI analysis','']];
    // the call's icon: red when it failed, blue when it went out to the team (or was an outbound call), green when it was answered
    const st=String(c.status||'').toLowerCase(), endTo=String(c.outcome||'').toLowerCase();
    const ph=/fail|no-answer|busy|cancel/.test(st)?['ph-miss','var(--rose)','var(--rose-soft)']:(/transfer/.test(endTo)||c.direction==='outbound')?['ph-out','var(--om-info)','var(--brand-soft)']:['ph-in','var(--teal)','var(--teal-soft)'];
    $('#drawer').innerHTML=`<div class="dhead"><div class="who"><div class="av" style="background:${ph[2]};color:${ph[1]}" title="${esc(nice(c.status))}">${icon(ph[0])}</div></div><div style="flex:1;min-width:0"><h2>${esc(n)}</h2><p>${esc(nice(c.direction))}</p><div style="display:flex;gap:6px;margin-top:10px;flex-wrap:wrap">${resultPill(a,c.status)}${callResult(a,c.status)&&!/^(completed|in-progress)$/i.test(c.status||'')?pill(c.status):''}${knownBadge}</div></div><button class="iconbtn" type="button" onclick="callReport()" aria-label="Download the call report" title="Download the call report">${icon('down')}</button><button class="iconbtn" type="button" onclick="callData()" aria-label="Download the call's data as a JSON file" title="Download the call's data (JSON)">${icon('file')}</button><button class="iconbtn" type="button" onclick="closeDrawer()" aria-label="Close">${icon('x')}</button></div>
    <div id="callPlayer"></div><div id="callQuick" hidden></div>
    <div class="tabs dtabs" role="tablist" aria-label="Call details" onkeydown="drawerTabKey(event)">${tabs.map(([id,l,cnt],i)=>`<button type="button" role="tab" id="dt-${id}" aria-controls="dp-${id}" aria-selected="${i===0}" tabindex="${i===0?0:-1}" class="${i===0?'on':''}" onclick="drawerTab('${id}')">${l}${cnt?` <span class="tag" style="height:20px;margin-left:4px">${cnt}</span>`:''}</button>`).join('')}</div>
    <div class="dbody">
      ${panel('overview',()=>
        S('AI summary',`<div class="summary">${icon('spark')}<div>${esc(a.Summary||c.summary||'No AI summary yet for this call.')}<div style="font-size:var(--fs-sub);color:var(--muted);margin-top:6px">Intent: ${nice(a.Intent)}${(c.outcome||c.EndReason)?` · ${esc(c.outcome||c.EndReason)}`:''}</div></div></div>`)+
        S('AI insights',`<div id="anTop"><div class="empty">Appears once the call is analysed.</div></div>`)+
        S('Call facts',`<div class="facts-grid">${[['Duration',fDur(c.durationSeconds)],['Started',fDate(c.startedAt)],['AI agent',c.persona||c.flow||'—'],['Verified',c.verified==null?'—':c.verified?'Yes':'No'],['Known',c.known==null?'—':c.known?'Yes':'No'],['Recording',recFact(c)]].map(([l,v])=>`<div><small>${l}</small><b>${esc(v)}</b></div>`).join('')}</div>`))}
      ${panel('convo',()=>S('',`<div id="convoBox">${lines?'':'<div class="empty">Transcript unavailable for this call.</div>'}</div>`))}
      ${panel('analysis',()=>S('',`<div id="analysisBox"><div class="empty">Loading analysis…</div></div>`))}
    </div>`;
    $('#drawer').classList.add('open');$('#scrim').classList.add('open');
    if(window.loadAnalysis)loadAnalysis(encodeURIComponent(sid),c);
  }catch{toast('Call details are unavailable')}
}
// The drawer's tabs: one panel shows at a time; the arrow keys move between the tabs
function drawerTab(id){
  const d=$('#drawer');
  d.querySelectorAll('.dtabs button').forEach(b=>{const on=b.id==='dt-'+id;b.classList.toggle('on',on);b.setAttribute('aria-selected',on);b.tabIndex=on?0:-1});
  d.querySelectorAll('.dpanel').forEach(p=>{p.hidden=p.id!=='dp-'+id});
  const body=d.querySelector('.dbody');if(body)body.scrollTop=0;
}
function drawerTabKey(e){
  if(e.key!=='ArrowRight'&&e.key!=='ArrowLeft')return;
  const bs=[...e.currentTarget.querySelectorAll('button')],i=bs.indexOf(document.activeElement);
  if(i<0)return;
  const to=bs[(i+(e.key==='ArrowRight'?1:-1)+bs.length)%bs.length];
  to.focus();drawerTab(to.id.slice(3));e.preventDefault();
}
function closeDrawer(){$('#drawer').classList.remove('open');$('#scrim').classList.remove('open');if(window.callPlayer)callPlayer.stop()}

/* ================= palette / pop / export ================= */
let palSel=0,palItems=[];
function palData(q){q=(q||'').toLowerCase();const pages=allowedNav().flatMap(g=>g[1]).map(n=>({g:'Pages',l:n[1],ic:n[2],run:()=>go(n[0])}));
  const cs=calls().slice(0,40).map(c=>({g:'Calls',l:nameOf(c),ic:'phone',sub:`${fTime(c.startedAt)} · ${c.status||''}`,run:()=>openCall(encodeURIComponent(c.callSid))}));
  const acts=[{g:'Actions',l:'Toggle dark mode',ic:'moon',run:toggleTheme},{g:'Actions',l:'Export calls as CSV',ic:'down',run:exportCSV},{g:'Actions',l:'Refresh data',ic:'sync',run:load}];
  if(can(PAGE_PERM.webphone))acts.push({g:'Actions',l:'Open web phone',ic:'phone',run:()=>location.href='/phone'});
  return [...pages,...cs,...acts].filter(x=>!q||(x.l+' '+(x.sub||'')).toLowerCase().includes(q))}
function drawPal(){const q=$('#palq').value;palItems=palData(q);palSel=Math.min(palSel,Math.max(palItems.length-1,0));let g='',h='';
  palItems.forEach((x,i)=>{if(x.g!==g){g=x.g;h+=`<div class="palgrp">${g}</div>`}h+=`<button class="palitem ${i===palSel?'sel':''}" type="button" onmouseenter="palSel=${i};drawPal()" onclick="palRun(${i})">${icon(x.ic)}${esc(x.l)}${x.sub?`<small>${esc(x.sub)}</small>`:''}</button>`});
  $('#pallist').innerHTML=h||'<div class="empty">No results</div>'}
function openPal(){$('#pal').classList.add('open');$('#palq').value='';palSel=0;drawPal();setTimeout(()=>$('#palq').focus(),30)}
function closePal(){$('#pal').classList.remove('open')}
function palRun(i){const x=palItems[i];closePal();x&&x.run()}
function exportCSV(){const rows=calls(),cols=['callSid','caller','direction','flow','category','startedAt','durationSeconds','status','result','outcome','needsHuman','aiScore','recording'];
  const lines=[cols.join(','),...rows.map(r=>{const a=A(r.callSid),need=a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1';const row={...r,category:catMeta(catOf(r))[1],result:callResult(a,r.status)?.label||'',needsHuman:need?'yes':'no',aiScore:a.AssistantScore??''};return cols.map(k=>`"${String(row[k]??'').replaceAll('"','""')}"`).join(',')})];
  const a=document.createElement('a');a.href=URL.createObjectURL(new Blob([lines.join('\r\n')],{type:'text/csv'}));a.download='nova-calls.csv';a.click();URL.revokeObjectURL(a.href);
  if(current==='overview')exportOverviewReport();
  else toast('Exported '+rows.length+' calls')}
function exportOverviewReport(){
  const k=kpis(),c=calls(),att=attention(),needN=followN(analysis);
  const ch=charts(),inV=+(ch.direction?.incoming||k.incoming||0),outV=+(ch.direction?.outgoing||k.outgoing||0),aiV=+(k.aiHandled||0),mixMax=Math.max(inV,outV,aiV,needN,1);
  const groups=CATS.map(([key,l,col])=>({k:key,l,c:col,rows:c.filter(x=>catOf(x)===key)})).sort((a,b)=>b.rows.length-a.rows.length);
  const tot=c.length||1;
  const tiles=groups.map((g,gi)=>{const n=g.rows.length,pct=Math.round(n/tot*100),big=gi===0&&n>0,an2=g.rows.map(x=>A(x.callSid)).filter(a=>a.CallSid||a.callSid),need=an2.filter(a=>a.NeedsHuman===true||a.NeedsHuman===1||a.NeedsHuman==='1').length,sc=an2.filter(a=>a.AssistantScore!=null),rev=an2.length,avgT=n?fDur(avg(g.rows,x=>x.durationSeconds)):'—',resolved=rev?`${rev-need}/${rev}`:'—',ai=sc.length?String(Math.round(avg(sc,a=>a.AssistantScore))):'—';
    const body=n?(big?`<div class="cbc-stats"><div class="cbc-stat"><small>Avg time</small><b>${avgT}</b></div><div class="cbc-stat"><small>Resolved</small><b>${resolved}</b></div><div class="cbc-stat"><small>AI score</small><b>${ai}</b></div><div class="cbc-stat"><small>Follow up</small><b class="${need?'hum':''}">${need}</b></div></div>`:`<div><div class="cbc-rw">Avg time<b>${avgT}</b></div><div class="cbc-rw">Resolved<b>${resolved}</b></div><div class="cbc-rw">AI score<b>${ai}</b></div><div class="cbc-rw">Follow up<b class="${need?'hum':'na'}">${need}</b></div></div>`):'<div class="cbc-none">No calls yet</div>';
    return`<div class="cbc-tile ${big?'big':''} ${n?'':'zero'}" style="--c:${g.c}"><span class="cbc-hd"><u></u>${esc(g.l)}${big?'<span class="cbc-crown">Most calls</span>':''}</span><span class="cbc-bn"><b>${n}</b><span>calls</span><span class="cbc-pc">${pct}%</span></span><span class="cbc-shr"><i style="width:${pct}%"></i></span>${body}</div>`}).join('');
  const attHtml=att.length?att.map(it=>`<div class="qi"><div class="ico ${it.t}">${icon(it.ico)}</div><div class="body"><b>${esc(it.title)}</b><small>${esc(it.sub)}</small></div></div>`).join(''):'<div class="ok"><div class="ck">✓</div><div><b>All clear</b><span>Nothing needs your attention.</span></div></div>';
  const latest=[...c].slice(0,8).map(row=>{const cm=catMeta(catOf(row));return`<tr><td>${esc(nameOf(row))}</td><td>${fDate(row.startedAt)}</td><td>${fDur(row.durationSeconds)}</td><td>${esc(oMeta(row.status)[0])}</td><td>${esc(cm[1])}</td></tr>`}).join('')||'<tr><td colspan="5">No calls</td></tr>';
  const cssText=`:root{--ink:#0F1B33;--muted:#5B6A84;--line:#E4E9F2;--brand:#3E5BEF;--surface:#fff;--surface-2:#F7F9FD;--rose:#D6455A;--teal:#1FA374;--amber:#C98A14}*{box-sizing:border-box}body{margin:0;font:14.5px/1.5 "Plus Jakarta Sans",system-ui,sans-serif;color:var(--ink);background:#F4F5F8;padding:24px}h1{font-size:22px;margin:0 0 6px}h3{margin:0;font-size:19px}.sub{color:var(--muted);margin:0 0 18px}.kpis{display:grid;grid-template-columns:repeat(4,1fr);gap:14px;margin-bottom:18px}.kpi{background:#fff;border:1px solid var(--line);border-radius:16px;padding:14px 16px}.kpi b{display:block;font-size:28px;font-weight:800}.kpi small{color:var(--muted)}.ov-row{display:grid;grid-template-columns:minmax(0,1fr) 380px;gap:18px;margin-bottom:18px}.card{background:#fff;border:1px solid var(--line);border-radius:16px;padding:18px 20px}.cbc-bento{display:grid;grid-template-columns:1.25fr 1fr 1fr;gap:12px;margin-top:10px}.cbc-tile{border:1.5px solid var(--line);border-radius:18px;padding:16px;display:flex;flex-direction:column}.cbc-tile.big{grid-column:1;grid-row:1/span 2;padding:20px}.cbc-tile.zero{border-style:dashed;background:#FAFBFD}.cbc-hd{display:flex;align-items:center;gap:8px;font-weight:700}.cbc-hd u{width:10px;height:10px;border-radius:50%;background:var(--c);text-decoration:none}.cbc-crown{margin-left:auto;background:var(--c);color:#fff;font-size:12px;padding:2px 8px;border-radius:99px}.cbc-bn{display:flex;align-items:baseline;gap:8px;margin-top:10px}.cbc-bn b{font-size:34px;font-weight:800}.cbc-tile.big .cbc-bn b{font-size:56px}.cbc-pc{margin-left:auto;font-weight:800;color:var(--c)}.cbc-shr{height:7px;border-radius:99px;background:#EAEEF6;margin:10px 0 4px;overflow:hidden}.cbc-shr i{display:block;height:100%;background:var(--c)}.cbc-rw{display:flex;justify-content:space-between;padding:7px 0;border-top:1px solid #EEF1F8;color:var(--muted);font-size:13.5px}.cbc-rw b{color:var(--ink)}.cbc-rw b.hum,.cbc-stat b.hum{color:var(--rose)}.cbc-stats{display:grid;grid-template-columns:1fr 1fr;gap:8px;margin-top:12px}.cbc-stat{background:var(--surface-2);border:1px solid var(--line);border-radius:12px;padding:10px 12px}.cbc-stat small{display:block;color:var(--muted);font-size:12.5px}.cbc-stat b{font-size:18px}.cbc-dots{display:flex;flex-wrap:wrap;gap:4px;margin-top:auto;padding-top:12px}.cbc-dots i{width:14px;height:14px;border-radius:4px;background:var(--c);display:block}.cbc-dots i.hu{background:#fff;box-shadow:inset 0 0 0 2px var(--rose)}.cbc-none{margin-top:auto;padding-top:12px;color:#8391A8}.att{min-height:320px}.count{display:inline-block;padding:2px 10px;border-radius:99px;font-size:12px;font-weight:700;background:#E5F6EF;color:var(--teal)}.count.has{background:#FDECEF;color:var(--rose)}.qi{display:flex;gap:10px;padding:10px;border:1px solid var(--line);border-radius:12px;margin-top:8px;background:#FAFBFE}.qi .ico{width:32px;height:32px;border-radius:8px;display:grid;place-items:center;background:#FDECEF}.qi b{display:block;font-size:13.5px}.qi small{color:var(--muted);font-size:12.5px}.ok{display:flex;gap:12px;align-items:center;margin-top:12px;padding:12px;border-radius:12px;background:#F0FAF5;border:1px solid #D4EFE2}.ok .ck{width:34px;height:34px;border-radius:50%;background:var(--teal);color:#fff;display:grid;place-items:center}.mix-label{display:flex;justify-content:space-between;margin:14px 0 6px}.mix-track{height:8px;border-radius:99px;background:#EAEEF6;overflow:hidden}.mix-track i{display:block;height:100%;width:var(--mix-width);background:var(--mix-color,var(--brand))}.ah{display:flex;justify-content:space-between;align-items:center}table{width:100%;border-collapse:collapse;margin-top:10px}th,td{text-align:left;padding:10px 8px;border-bottom:1px solid #EEF1F8;font-size:13.5px}th{font-size:11.5px;text-transform:uppercase;letter-spacing:.6px;color:var(--muted)}@media print{.ov-row{break-inside:avoid}}@media(max-width:900px){.ov-row,.kpis,.cbc-bento{grid-template-columns:1fr}.cbc-tile.big{grid-column:auto;grid-row:auto}}`;
  const htmlDoc=`<!doctype html><html><head><meta charset="utf-8"><title>Nova Overview Report</title><style>${cssText}</style></head><body>
  <h1>Nova Overview</h1><p class="sub">Exported ${new Date().toLocaleString()} · ${c.length} calls in range · ${att.length} need attention</p>
  <div class="kpis">
    <div class="kpi"><small>Calls in period</small><b>${k.total??0}</b><small>${k.completed??0} completed · ${k.active??0} active</small></div>
    <div class="kpi"><small>AI handled</small><b>${k.aiHandled??0}</b><small>Incoming ${k.incoming??0} · outgoing ${k.outgoing??0}</small></div>
    <div class="kpi"><small>Avg duration</small><b>${fDur(k.avgDurationSeconds)}</b></div>
    <div class="kpi"><small>Follow up</small><b>${needN}</b></div>
  </div>
  <div class="ov-row">
    <section class="card"><h3>Calls by category</h3><p class="sub">${catSummary()}</p><div class="cbc-bento">${tiles}</div></section>
    <section class="card att"><div class="ah"><h3>Needs attention</h3><span class="count ${att.length?'has':''}">${att.length}</span></div><p class="sub">Live calls, new requests, and AI follow-ups</p>${attHtml}</section>
  </div>
  <div class="ov-row">
    <section class="card"><h3>Latest calls</h3><table><thead><tr><th>Caller</th><th>Time</th><th>Duration</th><th>Status</th><th>Category</th></tr></thead><tbody>${latest}</tbody></table></section>
    <section class="card"><h3>Call mix</h3>
      <div class="mix-label"><span>Incoming</span><b>${inV}</b></div><div class="mix-track"><i style="--mix-width:${(inV/mixMax*100).toFixed(1)}%;--mix-color:var(--brand)"></i></div>
      <div class="mix-label"><span>Outgoing</span><b>${outV}</b></div><div class="mix-track"><i style="--mix-width:${(outV/mixMax*100).toFixed(1)}%;--mix-color:var(--teal)"></i></div>
      <div class="mix-label"><span>Handled by AI</span><b>${aiV}</b></div><div class="mix-track"><i style="--mix-width:${(aiV/mixMax*100).toFixed(1)}%;--mix-color:var(--teal)"></i></div>
      <div class="mix-label"><span>Follow up</span><b>${needN}</b></div><div class="mix-track"><i style="--mix-width:${(needN/mixMax*100).toFixed(1)}%;--mix-color:var(--amber)"></i></div>
    </section>
  </div></body></html>`;
  const a=document.createElement('a');a.href=URL.createObjectURL(new Blob([htmlDoc],{type:'text/html'}));a.download='nova-overview-report.html';a.click();URL.revokeObjectURL(a.href);toast('Exported CSV + overview report')
}

const PAGES={overview,calls:callsPage,appointments:apptPage,leads:leadsPage,analytics:analyticsPage,insights:insightsPage,performance:perfPage,jobs:jobsPage,knowledge:knowledgePage,admin:adminPage};
function render(soft){const v=$('#view');
  const ae=soft&&document.activeElement&&$('#view')?.contains(document.activeElement)?document.activeElement:null;
  const focusId=ae?.id||null, focusVal=ae&&'value'in ae?ae.value:null, selStart=ae?.selectionStart, selEnd=ae?.selectionEnd;
  if(!soft)v.classList.remove('in');
  v.innerHTML=PAGES[current]?PAGES[current]():overview();
  if(current==='calls')drawCalls();
  bindLogout();
  const finish=()=>{bindLeadDnD();v.querySelectorAll('.track i').forEach(i=>{if(i.style.getPropertyValue('--w'))i.style.width=i.style.getPropertyValue('--w')});
    if(focusId){const el=byId(focusId);if(el){if(focusVal!=null&&'value'in el)el.value=focusVal;el.focus();try{if(selStart!=null)el.setSelectionRange(selStart,selEnd)}catch{}}}};
  if(soft){v.classList.add('in');v.querySelectorAll('.rv,.cbc-tile,table.hm td.v,.db,.adot').forEach(el=>{el.style.opacity='1';el.style.transform=el.classList.contains('adot')?'translate(-50%,-50%) scale(1)':'none';el.style.animation='none'});finish()}
  else requestAnimationFrame(()=>requestAnimationFrame(()=>{v.classList.add('in');countUp(v);finish()}))}

/* ================= boot ================= */
byId('range').addEventListener('change',()=>{const custom=byId('range').value==='custom';byId('fromDate').hidden=!custom;byId('toDate').hidden=!custom;if(!custom)load()});
byId('fromDate').onchange=load;byId('toDate').onchange=load;
byId('menuBtn').onclick=toggleSide;
byId('topExport').onclick=exportCSV;
byId('refresh').onclick=()=>load();
byId('themeBtn').onclick=toggleTheme;
byId('openSearch').onclick=openPal;
byId('scrim').onclick=()=>{closeDrawer();$('#sidebar').classList.remove('open')};
byId('pal').onclick=e=>{if(e.target===byId('pal'))closePal()};
byId('palq').addEventListener('input',()=>{palSel=0;drawPal()});
byId('palq').addEventListener('keydown',e=>{if(e.key==='ArrowDown'){palSel=Math.min(palSel+1,palItems.length-1);drawPal();e.preventDefault()}else if(e.key==='ArrowUp'){palSel=Math.max(palSel-1,0);drawPal();e.preventDefault()}else if(e.key==='Enter')palRun(palSel)});

async function doLogout(){await fetch('/api/auth/logout',{method:'POST',credentials:'same-origin'});location.replace('/login')}

document.addEventListener('keydown',e=>{if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='k'){e.preventDefault();$('#pal').classList.contains('open')?closePal():openPal()}
  else if(e.key==='Escape'){closePal();closeDrawer();$('#sidebar').classList.remove('open')}
  else if(e.key==='/'&&!/INPUT|TEXTAREA|SELECT/.test(document.activeElement.tagName)){e.preventDefault();openPal()}});
addEventListener('hashchange',()=>{const h=location.hash.slice(1);if(h!==current)go(h)});
const tip=$('#tip');
document.addEventListener('mouseover',e=>{const t=e.target.closest('[data-tip]');if(!t){tip.classList.remove('show');return}tip.innerHTML=t.dataset.tip;tip.classList.add('show')});
document.addEventListener('mousemove',e=>{if(!tip.classList.contains('show'))return;let x=e.clientX+14,y=e.clientY+14;tip.style.left=x+'px';tip.style.top=y+'px'});

function bindLogout(){document.querySelectorAll('.js-logout').forEach(el=>{el.onclick=async e=>{e.preventDefault();await doLogout()}})}
applyTheme(SAFE('nova-theme'));
updateTopCal();
const h=location.hash.slice(1);if(PAGES[h])current=h;
buildNav();
bindLogout();
load();
setInterval(()=>load(true),15000);

// expose for inline handlers
function setCatView(k){catView=k;render(true)}
window.go=go;window.openCall=openCall;window.closeDrawer=closeDrawer;window.setCallFilter=setCallFilter;window.deleteCall=deleteCall;window.setCatFilter=setCatFilter;
window.drawCalls=drawCalls;window.exportCSV=exportCSV;window.exportOverviewReport=exportOverviewReport;window.runQ=runQ;window.resolveQ=resolveQ;window.palRun=palRun;window.toggleTheme=toggleTheme;
window.hmOpen=hmOpen;window.setCatView=setCatView;window.openCatCalls=openCatCalls;window.setOutFilter=setOutFilter;window.setSevFilter=setSevFilter;window.omixOn=omixOn;window.omixOff=omixOff;window.sdOn=sdOn;window.sdOff=sdOff;
