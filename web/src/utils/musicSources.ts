/**
 * 音乐源定义（浏览器端直连第三方公开/免费音乐）。
 * 任一源不可用时，播放器按顺序自动切换到下一个源。
 *
 * 源分三类（下拉里分组展示）：
 *  - chart   榜单热歌：国内（网易云热歌）/ 国外（Apple Music 各国 Top100，30s 官方试听）
 *  - radio   国际电台：Radio Paradise / FIP / NTS 直播流，整曲连续播放（不可点选单曲）
 *  - library 免版税曲库：incompetech（CC-BY）/ SoundHelix（测试音轨）
 */
export type MusicSourceKind = 'chart' | 'radio' | 'library'

export interface MusicTrack {
  title: string
  artist?: string
  /** 可播直链；惰性解析的源（Apple 榜单）首次播放前为空串，由 resolveUrl 解析后回写 */
  url: string
  /** 封面（榜单类源提供；电台取频道图） */
  cover?: string
  /** 30 秒官方试听片段（Apple / Deezer 一类预览源） */
  preview?: boolean
  /** 直播流（无 ended 事件，切台靠手动或失败兜底） */
  stream?: boolean
  durationSec?: number
  /** 榜单地区标记（如 US / GB），列表里做小徽标用 */
  region?: string
  /** 惰性解析可播直链：点击播放时才请求，避免一次性上百次 API 调用触发限流 */
  resolveUrl?: () => Promise<string>
}

export interface MusicSource {
  /** 稳定标识（用于记住上次选择的源） */
  id: string
  name: string
  kind: MusicSourceKind
  region?: 'cn' | 'intl'
  /** 下拉里的补充说明（如「30s 试听」「直播流」） */
  note?: string
  /** 拉取该源的曲目列表；可失败抛出，由播放器捕获后切换下一源 */
  fetchTracks(): Promise<MusicTrack[]>
}

/** 下拉分组（顺序即展示顺序） */
export const MUSIC_SOURCE_GROUPS: { label: string; kinds: MusicSourceKind[] }[] = [
  { label: '榜单热歌', kinds: ['chart'] },
  { label: '国际电台（直播）', kinds: ['radio'] },
  { label: '免版税曲库', kinds: ['library'] },
]

// ---------------------------------------------------------------- 缓存

const LIST_TTL = 8 * 60 * 1000
const PREVIEW_TTL = 60 * 60 * 1000

const listCache = new Map<string, { at: number; tracks: MusicTrack[] }>()
const previewCache = new Map<string, { at: number; url: string }>()

/** 列表级缓存：避免切歌/重开面板时重复打第三方接口（第三方有限流） */
async function cachedList(key: string, load: () => Promise<MusicTrack[]>): Promise<MusicTrack[]> {
  const hit = listCache.get(key)
  if (hit && Date.now() - hit.at < LIST_TTL) return hit.tracks
  const tracks = await load()
  if (tracks.length) listCache.set(key, { at: Date.now(), tracks })
  return tracks
}

const normalize = (s: string) => (s || '').toLowerCase().replace(/\s+/g, ' ').trim()

// ---------------------------------------------------------------- 网易云热歌（Meting 网关）

/** Meting 接口返回的条目结构（子字段按需使用） */
interface MetingItem {
  name?: string
  artist?: string
  url?: string
  pic?: string
}

const METING_API = 'https://api.injahow.cn/meting/'
/** 网易云官方热歌榜 */
const NETEASE_HOT_PLAYLIST = '3778678'

async function fetchMetingList(playlistId: string): Promise<(MetingItem & { id: string })[]> {
  const url = `${METING_API}?server=netease&type=playlist&id=${playlistId}`
  const res = await fetch(url, { signal: AbortSignal.timeout(12000) })
  if (!res.ok) throw new Error('meting http ' + res.status)
  const data = (await res.json()) as unknown[]
  const rows = Array.isArray(data) ? data : []
  return rows.map((r) => {
    const it = (r || {}) as MetingItem
    const id = String(it.url || '').match(/id=(\d+)/)?.[1] || String(it.pic || '').match(/id=(\d+)/)?.[1] || ''
    return { ...it, id }
  })
}

// ---------------------------------------------------------------- Apple Music 各国 Top100（30s 试听）

/** 覆盖地区：美/英/德/法/日 —— 合并去重后即为「大量国外热门歌曲」 */
const ITUNES_MARKETS = ['us', 'gb', 'de', 'fr', 'jp'] as const

interface ItunesRssEntry {
  'im:name'?: { label?: string }
  'im:artist'?: { label?: string }
  'im:image'?: { label?: string }[]
  id?: { attributes?: { 'im:id'?: string } }
}

interface ItunesSearchResult {
  trackName?: string
  artistName?: string
  previewUrl?: string
  artworkUrl100?: string
}

/** 取最大一档封面（RSS 提供 55/60/170 三档） */
function pickItunesCover(images?: { label?: string }[]): string | undefined {
  const labels = (images ?? []).map((i) => i.label).filter((x): x is string => !!x)
  return labels.length ? labels[labels.length - 1] : undefined
}

async function fetchItunesMarket(cc: string): Promise<MusicTrack[]> {
  const res = await fetch(`https://itunes.apple.com/${cc}/rss/topsongs/limit=100/json`, {
    signal: AbortSignal.timeout(12000),
  })
  if (!res.ok) throw new Error(`itunes ${cc} http ${res.status}`)
  const json = (await res.json()) as { feed?: { entry?: ItunesRssEntry[] } }
  const entries = json?.feed?.entry ?? []
  return entries
    .map((e) => {
      const title = (e['im:name']?.label ?? '').trim()
      const artist = (e['im:artist']?.label ?? '').trim()
      const track: MusicTrack = {
        title,
        artist,
        url: '',
        cover: pickItunesCover(e['im:image']),
        preview: true,
        region: cc.toUpperCase(),
        resolveUrl: () => resolveApplePreview(title, artist, cc),
      }
      return track
    })
    .filter((t) => !!t.title)
}

/** 把各国榜单合并、按「歌名+歌手」去重，保留首次出现的地区标记 */
async function fetchAppleChart(): Promise<MusicTrack[]> {
  const settled = await Promise.allSettled(ITUNES_MARKETS.map((cc) => fetchItunesMarket(cc)))
  const merged: MusicTrack[] = []
  const seen = new Set<string>()
  for (const r of settled) {
    if (r.status !== 'fulfilled') continue
    for (const t of r.value) {
      const key = `${normalize(t.title)}|${normalize(t.artist ?? '')}`
      if (seen.has(key)) continue
      seen.add(key)
      merged.push(t)
    }
  }
  if (!merged.length) throw new Error('itunes charts unavailable')
  return merged
}

/** 惰性解析某首歌的 30s 试听直链（iTunes Search，命中缓存不重复请求） */
async function resolveApplePreview(title: string, artist: string, cc: string): Promise<string> {
  const key = `${normalize(title)}|${normalize(artist)}|${cc}`
  const hit = previewCache.get(key)
  if (hit && Date.now() - hit.at < PREVIEW_TTL) return hit.url

  const term = encodeURIComponent(`${artist} ${title}`.trim())
  const res = await fetch(
    `https://itunes.apple.com/search?media=music&entity=song&limit=10&country=${cc}&term=${term}`,
    { signal: AbortSignal.timeout(10000) },
  )
  if (!res.ok) throw new Error('itunes search ' + res.status)
  const json = (await res.json()) as { results?: ItunesSearchResult[] }
  const results = (json?.results ?? []).filter((r) => !!r.previewUrl)

  const wanted = normalize(title)
  const wantedArtist = normalize(artist)
  const matched =
    results.find((r) => normalize(r.trackName ?? '') === wanted && normalize(r.artistName ?? '') === wantedArtist) ??
    results.find((r) => normalize(r.trackName ?? '') === wanted) ??
    results.find((r) => normalize(r.trackName ?? '').includes(wanted)) ??
    results[0]

  const url = matched?.previewUrl
  if (!url) throw new Error('preview unavailable')
  previewCache.set(key, { at: Date.now(), url })
  return url
}

// ---------------------------------------------------------------- 国际电台（直播流）

/**
 * 国际电台精选：全部为可被第三方页面直接嵌入的 mp3 直播流（实测 audio/mpeg）。
 * 说明：曾评估 SomaFM，但其 ice 节点对 `Referer` 含 localhost 的请求返回 403（实测），
 * 而本应用就是跑在 localhost:6500，因此不采用；改用 Radio Paradise / FIP / NTS。
 */
const INTL_RADIO_STATIONS: { title: string; artist: string; region: string; url: string }[] = [
  { title: 'Radio Paradise · Main Mix', artist: '美国 · 精选摇滚/独立', region: 'US', url: 'https://stream.radioparadise.com/mp3-320' },
  { title: 'FIP', artist: '法国广播 · 多元音乐', region: 'FR', url: 'https://icecast.radiofrance.fr/fip-midfi.mp3' },
  { title: 'FIP Rock', artist: '法国广播 · 摇滚', region: 'FR', url: 'https://icecast.radiofrance.fr/fiprock-midfi.mp3' },
  { title: 'FIP Pop', artist: '法国广播 · 流行', region: 'FR', url: 'https://icecast.radiofrance.fr/fippop-midfi.mp3' },
  { title: 'FIP Groove', artist: '法国广播 · 律动/放克', region: 'FR', url: 'https://icecast.radiofrance.fr/fipgroove-midfi.mp3' },
  { title: 'FIP Jazz', artist: '法国广播 · 爵士', region: 'FR', url: 'https://icecast.radiofrance.fr/fipjazz-midfi.mp3' },
  { title: 'FIP Electro', artist: '法国广播 · 电子', region: 'FR', url: 'https://icecast.radiofrance.fr/fipelectro-midfi.mp3' },
  { title: 'FIP World', artist: '法国广播 · 世界音乐', region: 'FR', url: 'https://icecast.radiofrance.fr/fipworld-midfi.mp3' },
  { title: 'NTS Radio 1', artist: '伦敦 · 地下/电子/实验', region: 'UK', url: 'https://stream-relay-geo.ntslive.net/stream' },
  { title: 'NTS Radio 2', artist: '伦敦 · 灵魂/爵士/世界', region: 'UK', url: 'https://stream-relay-geo.ntslive.net/stream2' },
]

/** 电台源是静态清单，不需要网络请求即可出列表（点击播放时才真正建立连接） */
async function fetchInternationalRadio(): Promise<MusicTrack[]> {
  return INTL_RADIO_STATIONS.map((s) => ({
    title: s.title,
    artist: s.artist,
    url: s.url,
    stream: true,
    region: s.region,
  }))
}

// ---------------------------------------------------------------- 免版税曲库

/** incompetech（Kevin MacLeod）实测可达曲目：file = 文件名（不含扩展名） */
const INCOMPETECH_TRACKS: { title: string; file: string }[] = [
  { title: 'Carefree', file: 'Carefree' },
  { title: 'Fireflies and Stardust', file: 'Fireflies and Stardust' },
  { title: 'Wallpaper', file: 'Wallpaper' },
  { title: 'Pixelland', file: 'Pixelland' },
  { title: 'Sardana', file: 'Sardana' },
  { title: 'Cheery Monday', file: 'Cheery Monday' },
  { title: 'Thinking Music', file: 'Thinking Music' },
]

// ---------------------------------------------------------------- 源列表

export const musicSources: MusicSource[] = [
  {
    id: 'netease-hot',
    name: '网易云热歌',
    kind: 'chart',
    region: 'cn',
    note: '国内热歌榜',
    fetchTracks: () =>
      cachedList('netease-hot', async () => {
        const items = await fetchMetingList(NETEASE_HOT_PLAYLIST)
        const tracks = items
          .filter((it) => it.id)
          .map((it) => ({
            title: it.name || '未知歌曲',
            artist: it.artist || '',
            url: METING_API + '?server=netease&type=url&id=' + it.id,
          }))
        if (!tracks.length) throw new Error('netease empty')
        return tracks
      }),
  },
  {
    id: 'apple-world',
    name: 'Apple 全球热歌榜',
    kind: 'chart',
    region: 'intl',
    note: '美/英/德/法/日 Top100 · 30s 试听',
    fetchTracks: () => cachedList('apple-world', fetchAppleChart),
  },
  {
    id: 'intl-radio',
    name: '国际电台精选',
    kind: 'radio',
    region: 'intl',
    note: 'Radio Paradise / FIP / NTS · 直播',
    fetchTracks: () => cachedList('intl-radio', fetchInternationalRadio),
  },
  {
    // Kevin MacLeod 公开曲库（CC-BY；字段里带署名以满足转载规范）。
    // 文件名为 incompetech 直链实测可达的曲目（2026-09 节点验证）。
    id: 'incompetech',
    name: 'Kevin MacLeod（incompetech）',
    kind: 'library',
    note: 'CC-BY 免版税',
    fetchTracks: async () =>
      INCOMPETECH_TRACKS.map((t) => ({
        title: t.title,
        artist: 'Kevin MacLeod · incompetech.com (CC-BY)',
        url: 'https://incompetech.com/music/royalty-free/mp3-royaltyfree/' + encodeURIComponent(t.file) + '.mp3',
      })),
  },
  {
    id: 'soundhelix',
    name: 'SoundHelix',
    kind: 'library',
    note: '测试音轨',
    fetchTracks: async () =>
      Array.from({ length: 17 }, (_, i) => ({
        title: `SoundHelix Song ${i + 1}`,
        artist: 'SoundHelix (free demo)',
        url: `https://www.soundhelix.com/examples/mp3/SoundHelix-Song-${i + 1}.mp3`,
      })),
  },
]
