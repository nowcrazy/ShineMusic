<script setup lang="ts">
/**
 * PlayerBar：全局播放器组件（底部迷你播放条 + 点击展开的全屏播放页）。
 * 消费 services/player 的全局单例状态 usePlayer()。
 *
 * 增强点：
 * - 视觉：封面黑胶唱片旋转（播放时转、暂停时停）、从封面提取主色做动态背景、律动频谱条；
 * - 歌词：沉浸模式（大字居中、逐行缩放渐隐、点击行跳转），可切换封面/歌词视图；
 * - 手势：封面区左右滑切歌、下滑关闭、双击收藏、单击切换歌词模式；
 * - 行为：收藏（library）、不感兴趣（feedback），播放/跳过/播完由 player 统一上报。
 */
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import {
  AlignLeft,
  AudioLines,
  Ban,
  ChevronDown,
  Heart,
  ListOrdered,
  ListMusic,
  ListPlus,
  MessageSquare,
  Pause,
  Play,
  Repeat1,
  Shuffle,
  SlidersHorizontal,
  SkipBack,
  SkipForward,
  X,
} from 'lucide-vue-next'
import { cyclePlayMode, nextTrack, playFromQueue, playerExpanded, previousTrack, seek, togglePlayback, usePlayer } from '@/services/player'
import { EQ_PRESETS } from '@/services/eq-presets'
import { addPlaylistTrack, favoriteIds, getPlaylists, toggleFavorite } from '@/services/library'
import { setFeedback } from '@/services/feedback'
import { isAuthenticated, requireLogin } from '@/services/session'
import { currentTheme } from '@/services/theme'
import { formatTime } from '@/utils/format'
import { buildBilingualLyricLines, parseLyricLines, type LyricLine } from '@/utils/lyrics'
import CoverArt from './CoverArt.vue'

const { state, setEqPreset } = usePlayer() // 全局播放器单例状态
const { t } = useI18n()
const expanded = playerExpanded // 全屏播放器是否展开（全局 ref，供 App.vue 返回拦截）
const lyricMode = ref(false) // 是否处于沉浸歌词模式（隐藏封面、歌词铺满）
const showTranslation = ref(true)
const eqPanelVisible = ref(false) // 音效预设选择弹层是否可见
const queuePanelVisible = ref(false) // 播放队列面板是否可见
const moreActionsVisible = ref(false)

/** 当前音效预设的本地化名称（音效按钮文案） */
const eqPresetName = computed(() => t(`player.eqPresets.${state.eqPreset}`))

/** 是否位于有自定义 tabbar 的页面（首页）：影响底部偏移量（132rpx 预留首页 tabbar 中间凸起按钮的高度） */
const props = withDefaults(defineProps<{ withTabbar?: boolean }>(), { withTabbar: false })
const bottomOffset = computed(() => `calc(env(safe-area-inset-bottom) + ${props.withTabbar ? 64 : 16}px)`)

// 播放进度百分比（0-100），无总时长时按 0 处理；拖动中以手指位置为准
const trackDuration = computed(() => state.currentTrack?.duration || 0)
const progress = computed(() => (dragging.value ? dragFraction.value * 100 : ratioOf(state.currentTime)))
const elapsedLabel = computed(() => formatTime(dragging.value ? dragSeconds.value : state.currentTime))
const durationLabel = computed(() => formatTime(state.currentTrack?.duration ?? 0))
const artistAlbumLabel = computed(() =>
  state.currentTrack?.album
    ? `${state.currentTrack.artist} · ${state.currentTrack.album}`
    : state.currentTrack?.artist ?? '',
)
const liked = computed(() =>
  state.currentTrack ? favoriteIds.value.has(state.currentTrack.id) : false,
)

// ===== 封面主色提取（仅 H5；失败或非 H5 时回退主题背景） =====
const palette = ref<{ c1: string; c2: string } | null>(null)

/** 把 0-255 通道转为 #RRGGBB。 */
function toHex(r: number, g: number, b: number): string {
  const hex = (value: number) => Math.max(0, Math.min(255, Math.round(value))).toString(16).padStart(2, '0')
  return `#${hex(r)}${hex(g)}${hex(b)}`
}

/** #RRGGBB + alpha -> rgba(...)。 */
function hexToRgba(hex: string, alpha: number): string {
  const value = hex.replace('#', '')
  const r = parseInt(value.slice(0, 2), 16)
  const g = parseInt(value.slice(2, 4), 16)
  const b = parseInt(value.slice(4, 6), 16)
  return `rgba(${r}, ${g}, ${b}, ${alpha})`
}

/**
 * 从图片 URL 提取两个主色（饱和度/亮度评分最高的色 + 平均色）。
 * 仅 H5 有效：使用 canvas 采样；跨域图片会因画布污染失败，此时返回 null。
 */
function extractPalette(url: string): Promise<{ c1: string; c2: string } | null> {
  return new Promise((resolve) => {
    // #ifdef H5
    try {
      const doc = (globalThis as any).document
      const ImageCtor = (globalThis as any).Image
      if (!doc || !ImageCtor) {
        resolve(null)
        return
      }
      const img = new ImageCtor()
      img.crossOrigin = 'anonymous'
      img.onload = () => {
        try {
          const size = 24
          const canvas = doc.createElement('canvas')
          canvas.width = size
          canvas.height = size
          const context = canvas.getContext('2d')
          if (!context) {
            resolve(null)
            return
          }
          context.drawImage(img, 0, 0, size, size)
          const { data } = context.getImageData(0, 0, size, size)
          let sumR = 0
          let sumG = 0
          let sumB = 0
          let count = 0
          let best = { r: 0, g: 0, b: 0, score: -1 }
          for (let i = 0; i < data.length; i += 4) {
            if (data[i + 3] < 128) continue
            const r = data[i]
            const g = data[i + 1]
            const b = data[i + 2]
            sumR += r
            sumG += g
            sumB += b
            count++
            const max = Math.max(r, g, b)
            const min = Math.min(r, g, b)
            const saturation = max === 0 ? 0 : (max - min) / max
            const luminance = (0.299 * r + 0.587 * g + 0.114 * b) / 255
            const score = saturation * 0.75 + luminance * 0.25
            if (score > best.score) best = { r, g, b, score }
          }
          if (!count) {
            resolve(null)
            return
          }
          resolve({
            c1: toHex(best.r, best.g, best.b),
            c2: toHex(sumR / count, sumG / count, sumB / count),
          })
        } catch {
          resolve(null)
        }
      }
      img.onerror = () => resolve(null)
      img.src = url
    } catch {
      resolve(null)
    }
    // #endif
    // #ifndef H5
    resolve(null)
    // #endif
  })
}

// 曲目封面变化时重新取色（封面为空则清空，回退主题背景）
watch(
  () => state.currentTrack?.cover,
  (cover) => {
    palette.value = null
    if (!cover) return
    void extractPalette(cover).then((result) => {
      if (state.currentTrack?.cover === cover) palette.value = result
    })
  },
)

/** 全屏页动态背景：叠加封面取色的径向渐变，无取色时用主题背景。 */
const overlayStyle = computed(() => {
  // 自定义图片主题由 --sm-page-bg 提供整页壁纸与遮罩；不要用唱片封面渐变覆盖它。
  if (currentTheme.value === 'custom' || !palette.value) return {}
  return {
    backgroundColor: '#262e2b',
    backgroundImage: `radial-gradient(120% 70% at 50% 0%, ${hexToRgba(palette.value.c1, 0.16)} 0%, transparent 62%)`,
  }
})

// ===== 歌词展示 =====
const lyricLines = computed(() => buildBilingualLyricLines(state.currentLyric, state.currentTranslation))
const hasTranslation = computed(() => !!state.currentTranslation?.content.trim())
// Unsynchronized or partially aligned translations remain available as a separately labeled text.
const standaloneTranslation = computed(() => {
  const translation = state.currentTranslation
  if (!translation || !showTranslation.value) return ''
  const translated = parseLyricLines(translation.content, translation.format)
  const timed = translated.filter((line) => line.time >= 0 && line.text)
  const pairedCount = lyricLines.value.filter((line) => line.translatedText).length
  if (timed.length && pairedCount === timed.length) return ''
  return translated.map((line) => line.text).filter(Boolean).join('\n')
})

/** 当前高亮行（仅 LRC 有效；纯文本返回 -1） */
const activeLyricIndex = computed(() => {
  if (state.currentLyric?.format !== 'lrc') return -1
  const lines = lyricLines.value
  let idx = -1
  for (let i = 0; i < lines.length; i++) {
    if (lines[i].time >= 0 && lines[i].time <= state.currentTime) idx = i
    else if (lines[i].time > state.currentTime) break
  }
  return idx
})

/** 当前行内的播放进度 0~1（按当前行到下一行的时间区间计算；末行取曲目时长） */
const activeLineProgress = computed(() => {
  if (state.currentLyric?.format !== 'lrc') return 0
  const index = activeLyricIndex.value
  const line = lyricLines.value[index]
  if (!line) return 0
  const start = line.time
  const end = lyricLines.value[index + 1]?.time ?? (state.currentTrack?.duration ?? 0)
  if (!(end > start)) return 0
  return Math.min(1, Math.max(0, (state.currentTime - start) / (end - start)))
})

/** 扫光位置：仅当前行返回内联 CSS 变量，其余行走样式表默认值 */
function lyricSweepStyle(index: number) {
  if (index !== activeLyricIndex.value) return undefined
  return { '--lyric-sweep': `${(activeLineProgress.value * 100).toFixed(2)}%` }
}

/** 与当前行的距离分级：仅横屏样式消费，竖屏不受影响 */
function lyricDistanceClass(index: number): string {
  if (activeLyricIndex.value < 0) return ''
  const distance = Math.abs(index - activeLyricIndex.value)
  if (distance === 0) return ''
  if (distance <= 3) return `dist-${distance}`
  return 'dist-far'
}

// —— 点击歌词行的一次性高亮反馈 ——
const previewIndex = ref(-1)
let previewTimer: ReturnType<typeof setTimeout> | undefined

/** 点击 LRC 行：先闪一下该行，再跳转到行时间；非 LRC 行不响应 */
function onLyricLineTap(line: LyricLine, index: number) {
  if (line.time < 0) return
  previewIndex.value = index
  if (previewTimer) clearTimeout(previewTimer)
  previewTimer = setTimeout(() => {
    previewIndex.value = -1
  }, 600)
  seek(line.time)
  resumeLyricFollow()
}

// ===== 歌词滚动：让当前行始终垂直居中 =====
// scroll-into-view 只会把目标行对齐到顶部，这里改为按“行中心 = 视口中心”计算 scroll-top。
const lyricScrollTop = ref(0) // 绑定到 scroll-view 的 scroll-top
const lyricPad = ref(0) // 上下留白高度，保证首/末行也能滚到中间
let lyricScrollPos = 0 // 记录当前实际滚动位置（由 @scroll 回写）
const LYRIC_FOLLOW_DELAY = 3000
let lyricBrowsing = false
let lyricTouching = false
let lyricReturnTimer: ReturnType<typeof setTimeout> | undefined
let lyricCenterRequest = 0

function clearLyricReturnTimer() {
  if (lyricReturnTimer !== undefined) clearTimeout(lyricReturnTimer)
  lyricReturnTimer = undefined
}

function resetLyricFollow() {
  clearLyricReturnTimer()
  lyricBrowsing = false
  lyricTouching = false
  lyricCenterRequest++
}

function resumeLyricFollow() {
  resetLyricFollow()
  void centerActiveLyric()
}

function scheduleLyricReturn() {
  clearLyricReturnTimer()
  if (!expanded.value || !lyricBrowsing || lyricTouching) return
  lyricReturnTimer = setTimeout(resumeLyricFollow, LYRIC_FOLLOW_DELAY)
}

function onLyricTouchStart() {
  clearLyricReturnTimer()
  lyricCenterRequest++
  lyricBrowsing = true
  lyricTouching = true
}

function onLyricTouchEnd() {
  lyricTouching = false
  scheduleLyricReturn()
}

function onLyricWheel() {
  lyricCenterRequest++
  lyricBrowsing = true
  scheduleLyricReturn()
}

/** scroll-view 滚动回调：记录当前位置，供居中计算使用。 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any
function onLyricScroll(event: any) {
  lyricScrollPos = event?.detail?.scrollTop ?? 0
  // 只有手动浏览（包括松手后的惯性滚动）才延长等待，自动滚动不影响计时。
  if (lyricBrowsing) scheduleLyricReturn()
}

/**
 * 留白、实际滚动位置同步后重新测量，避免用旧布局计算行中心。
 * 查询跨 App 渲染桥时可能异步返回，手动浏览或新一次定位会使旧请求失效。
 */
async function centerActiveLyric() {
  const request = ++lyricCenterRequest
  if (!expanded.value || lyricBrowsing) return
  const index = activeLyricIndex.value
  const isCurrent = () => request === lyricCenterRequest && expanded.value
    && !lyricBrowsing && activeLyricIndex.value === index
  // 注意：这里不能用 .in(instance) —— App 端（app-plus）会把带组件作用域的查询
  // 派发到“当前活动页面”的 webview，切页瞬间会命中不存在的节点并让视图层抛错
  // （Cannot read properties of undefined (reading '$')），导致新页面白屏/卡在加载态。
  // 页面级查询只在当前页 DOM 内查找；`.lyric-view` 全应用唯一，找不到时会安全返回空。
  type LyricRect = { top: number; height: number }
  const measure = () => new Promise<{ view?: LyricRect; line?: LyricRect; start?: LyricRect; scrollTop: number }>((resolve) => {
    const query = uni.createSelectorQuery().select('.lyric-view').boundingClientRect()
    if (index >= 0) query.select(`#lyric-line-${index}`).boundingClientRect()
    query.select('.lyric-view').scrollOffset(() => {})
    query.select('.lyric-view .lyric-spacer').boundingClientRect()
    query.exec((result) => resolve({
      view: Array.isArray(result[0]) ? result[0][0] : result[0],
      line: index >= 0 ? (Array.isArray(result[1]) ? result[1][0] : result[1]) : undefined,
      scrollTop: result[index >= 0 ? 2 : 1]?.scrollTop ?? lyricScrollPos,
      start: result[index >= 0 ? 3 : 2],
    }))
  })

  await nextTick()
  let bounds = await measure()
  if (!isCurrent() || !bounds.view?.height) return
  const timed = state.currentLyric?.format === 'lrc' && lyricLines.value.some((line) => line.time >= 0)
  const pad = timed ? Math.ceil(bounds.view.height / 2) : 0
  if (pad !== lyricPad.value) {
    lyricPad.value = pad
    await nextTick()
    bounds = await measure()
  }
  if (!isCurrent() || index < 0) return
  // 手动滑动后目标可能与上一次绑定值相同，先同步实际位置才能再次下发目标。
  if (lyricScrollTop.value !== bounds.scrollTop) {
    lyricScrollTop.value = bounds.scrollTop
    await nextTick()
  }
  if (!isCurrent()) return
  bounds = await measure()
  if (!isCurrent() || !bounds.view?.height || !bounds.line || !bounds.start) return
  // uni 的平滑滚动通过 transform 实现；相对内容起点测量可抵消进行中的动画位移。
  const target = bounds.line.top - bounds.start.top + bounds.line.height / 2 - bounds.view.height / 2
  lyricScrollTop.value = Math.max(0, Math.round(target))
}

// 高亮行变化时重新居中（等 DOM 更新后再测量）
watch(activeLyricIndex, () => {
  void nextTick(() => centerActiveLyric())
})

// 切换曲目/歌词时复位滚动位置并重新居中
watch(
  () => state.currentLyric,
  () => {
    resetLyricFollow()
    lyricScrollPos = 0
    lyricScrollTop.value = 0
    lyricPad.value = 0
    void nextTick(() => centerActiveLyric())
  },
)

// 歌词内容变化 / 展开全屏 / 切换歌词模式时，尺寸或内容改变，需重新测量
watch(
  () => lyricLines.value.length,
  () => {
    void nextTick(() => centerActiveLyric())
  },
)
watch(expanded, (open) => {
  resetLyricFollow()
  if (open) void nextTick(() => centerActiveLyric())
})
watch(lyricMode, () => {
  resumeLyricFollow()
})
watch(showTranslation, () => {
  void nextTick(() => centerActiveLyric())
})
watch([() => state.audioError, moreActionsVisible], () => {
  void centerActiveLyric()
})

// 旋转屏幕/窗口尺寸变化后重新测量（横竖屏切换会改变歌词区高度）
function onWindowResize() {
  syncLandscape()
  void nextTick(() => centerActiveLyric())
}

// 屏幕方向交给系统与 manifest 的 screenOrientation 统一管理（portrait + landscape 双向），
// 这里不再在运行时锁定竖屏，否则全应用横屏无法生效。

// ===== 横屏 / 宽视口双栏检测与左右分栏拖拽 =====
// 与样式层媒体查询保持同一组条件：横屏且 ≥560px，或触屏宽视口（折叠屏展开竖持 / 平板竖屏）。
// 双栏下左栏（封面+控制）与右栏（歌词浮层卡）比例可拖拽调整，双击分隔条复位。
const LANDSCAPE_QUERY = '(orientation: landscape) and (min-width: 560px)'
const WIDE_TOUCH_QUERY = '(hover: none) and (pointer: coarse) and (min-width: 560px) and (min-aspect-ratio: 2/3)'
const isLandscape = ref(false)
const SPLIT_STORAGE_KEY = 'sm-player-split'
const SPLIT_MIN = 0.3
const SPLIT_MAX = 0.7
const SPLIT_DEFAULT = 0.55
const splitRatio = ref(SPLIT_DEFAULT)
// 全屏播放器根节点（App 端为组件实例需取 $el；H5 / 浏览器直接是 DOM）
const overlayElRef = ref<HTMLElement | { $el?: HTMLElement } | null>(null)

/** 把比例收敛到合法区间 */
function clampRatio(value: number): number {
  return Math.min(SPLIT_MAX, Math.max(SPLIT_MIN, value))
}

/** 读取持久化的分栏比例（异常值回退默认） */
function loadSplitRatio() {
  const raw = uni.getStorageSync(SPLIT_STORAGE_KEY)
  const value = typeof raw === 'number' ? raw : Number(raw)
  if (Number.isFinite(value) && value >= SPLIT_MIN && value <= SPLIT_MAX) splitRatio.value = value
}

/** 重新计算横屏双栏态：优先 matchMedia（H5 / App 端 WebView 均可用），异常回退系统信息 */
function syncLandscape() {
  try {
    const w = globalThis as unknown as { matchMedia?: (q: string) => MediaQueryList }
    if (typeof w.matchMedia === 'function') {
      isLandscape.value = w.matchMedia(LANDSCAPE_QUERY).matches || w.matchMedia(WIDE_TOUCH_QUERY).matches
      return
    }
  } catch {
    // 忽略：走兜底
  }
  try {
    const info = uni.getSystemInfoSync()
    const { windowWidth = 0, windowHeight = 0 } = info
    isLandscape.value =
      windowWidth >= 560 &&
      (windowWidth > windowHeight || windowWidth / Math.max(windowHeight, 1) >= 2 / 3)
  } catch {
    isLandscape.value = false
  }
}

/** 全屏播放器根节点 DOM（供拖拽换算宽度） */
function overlayElement(): HTMLElement | null {
  const ref = overlayElRef.value
  if (!ref) return null
  if (ref instanceof HTMLElement) return ref
  return ref.$el ?? null
}

// —— 分隔条拖拽：拖动期间实时更新比例（左右栏宽度跟手），松手才落盘一次 ——
let resizing = false
let resizeStartX = 0
let resizeStartRatio = SPLIT_DEFAULT

function onResizerStart(event: TouchEvent) {
  const touch = event.touches[0]
  if (!touch) return
  resizing = true
  resizeStartX = touch.clientX
  resizeStartRatio = splitRatio.value
}

function onResizerMove(event: TouchEvent) {
  if (!resizing) return
  const touch = event.touches[0]
  if (!touch) return
  const el = overlayElement()
  const width = el?.clientWidth ?? 0
  if (!(width > 0)) return
  splitRatio.value = clampRatio(resizeStartRatio + (touch.clientX - resizeStartX) / width)
}

function onResizerEnd(event?: TouchEvent) {
  if (!resizing) return
  resizing = false
  // 位移 <8px 视为轻点（参与双击检测），否则是真实拖拽、落盘比例
  const touch = event?.changedTouches?.[0]
  const moved = touch ? Math.abs(touch.clientX - resizeStartX) : 0
  if (moved < 8) handleResizerDoubleTap()
  else uni.setStorageSync(SPLIT_STORAGE_KEY, splitRatio.value)
}

// —— 双击分隔条：两次轻点间隔 <320ms 视为双击，恢复默认比例并落盘 ——
let resizerTapTimer: ReturnType<typeof setTimeout> | undefined
function handleResizerDoubleTap() {
  if (resizerTapTimer) {
    clearTimeout(resizerTapTimer)
    resizerTapTimer = undefined
    splitRatio.value = SPLIT_DEFAULT
    uni.setStorageSync(SPLIT_STORAGE_KEY, SPLIT_DEFAULT)
    return
  }
  resizerTapTimer = setTimeout(() => {
    resizerTapTimer = undefined
  }, 320)
}

/** 全屏播放器容器样式：动态封面取色背景 + 横屏双栏时按拖拽比例内联覆盖网格列宽 */
const overlayStyleWithRatio = computed<Record<string, string>>(() => {
  const base = overlayStyle.value as Record<string, string>
  if (!isLandscape.value || lyricMode.value) return base ?? {}
  const left = splitRatio.value * 100
  return {
    ...base,
    gridTemplateColumns: `minmax(0, ${left}fr) minmax(0, ${100 - left}fr)`,
  }
})

// 分栏比例变化后歌词区宽度改变，重新居中当前行（拖动中逐帧触发，nextTick 合并足够轻）
watch(splitRatio, () => {
  void nextTick(() => centerActiveLyric())
})

// 恢复持久化比例
loadSplitRatio()

onMounted(() => {
  syncLandscape()
  uni.onWindowResize?.(onWindowResize)
  void centerActiveLyric()
})
onUnmounted(() => {
  resetLyricFollow()
  uni.offWindowResize?.(onWindowResize)
  if (previewTimer) clearTimeout(previewTimer)
  if (resizerTapTimer) clearTimeout(resizerTapTimer)
})

// ===== 律动频谱条（视觉动效，非真实频谱；播放时律动、暂停时静置） =====
// 每根条的样式一次性预计算：与响应式状态无关，避免播放中每次重渲染都重建 26 个样式对象。
const barStyles = Array.from({ length: 26 }, (_, index) => ({
  height: `${30 + ((index * 37) % 60)}%`,
  animationDuration: `${0.55 + (index % 5) * 0.14}s`,
  animationDelay: `${(index % 7) * 0.07}s`,
}))

// ===== 交互 =====
/** 展开全屏播放器 */
function openPlayer() {
  if (state.currentTrack) expanded.value = true
}

/** 切换沉浸歌词模式 */
function toggleLyricMode() {
  lyricMode.value = !lyricMode.value
}

/** 选择音效预设并立即应用、关闭弹层 */
function pickEqPreset(id: string) {
  setEqPreset(id)
  eqPanelVisible.value = false
}

/** 播放队列面板点击某曲：从该下标开始播放并关闭面板 */
function playAt(index: number) {
  playFromQueue(index)
  queuePanelVisible.value = false
}

/** 收藏 / 取消收藏当前曲目 */
async function handleLike() {
  if (!state.currentTrack) return
  if (!isAuthenticated.value) {
    requireLogin()
    return
  }
  try {
    await toggleFavorite(state.currentTrack)
  } catch {
    uni.showToast({ title: t('playback.operationFailed'), icon: 'none' })
  }
}

/** 打开当前曲目的评论页（评论区支持未登录浏览、登录后评论）。
 *  注意：不收起播放器，navigateTo 后原页面组件保留，返回时全屏播放器仍在展开状态。 */
function openComments() {
  if (!state.currentTrack) return
  uni.navigateTo({ url: `/pages/track/detail?id=${state.currentTrack.id}` })
}

/** 标记当前曲目“不感兴趣”，随后切到下一首 */
async function markNotInterested() {
  if (!state.currentTrack || !requireLogin()) return
  const trackId = state.currentTrack.id
  try {
    await setFeedback(trackId, 'not_interested')
    uni.showToast({ title: t('playback.lessLikeThis'), icon: 'none' })
    nextTrack()
  } catch {
    uni.showToast({ title: t('playback.operationFailed'), icon: 'none' })
  }
}

/** 加入歌单：登录拦截后拉取我的歌单，通过 ActionSheet 选择目标歌单 */
async function addToPlaylist() {
  if (!state.currentTrack || !requireLogin()) return
  try {
    const playlists = (await getPlaylists()).items
    if (!playlists.length) {
      uni.showToast({ title: t('playback.createPlaylistFirst'), icon: 'none' })
      return
    }
    uni.showActionSheet({
      itemList: playlists.map((playlist) => playlist.name),
      success: async ({ tapIndex }) => {
        const playlist = playlists[tapIndex]
        if (!playlist) return
        await addPlaylistTrack(playlist.id, state.currentTrack!.id)
        uni.showToast({ title: t('playback.addedToPlaylist'), icon: 'none' })
      },
    })
  } catch {
    uni.showToast({ title: t('playback.operationFailed'), icon: 'none' })
  }
}

// —— 封面区手势：左右滑切歌 / 下滑关闭 / 单击切换歌词模式 / 双击收藏 ——
let gestureStartX = 0
let gestureStartY = 0
let gestureMoved = false
let tapTimer: ReturnType<typeof setTimeout> | undefined

function onArtTouchStart(event: TouchEvent) {
  const touch = event.touches[0]
  if (!touch) return
  gestureStartX = touch.clientX
  gestureStartY = touch.clientY
  gestureMoved = false
}

function onArtTouchMove(event: TouchEvent) {
  const touch = event.touches[0]
  if (!touch) return
  if (Math.abs(touch.clientX - gestureStartX) > 12 || Math.abs(touch.clientY - gestureStartY) > 12) {
    gestureMoved = true
  }
}

function onArtTouchEnd(event: TouchEvent) {
  const touch = event.changedTouches[0]
  if (!touch) return
  const dx = touch.clientX - gestureStartX
  const dy = touch.clientY - gestureStartY
  // 横向滑动：左滑下一首、右滑上一首
  if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy)) {
    if (dx < 0) nextTrack()
    else previousTrack()
    return
  }
  // 下滑：关闭全屏播放器
  if (dy > 90 && Math.abs(dy) > Math.abs(dx)) {
    expanded.value = false
    return
  }
  // 未产生位移视为点击：双击收藏，单击切换歌词模式
  if (!gestureMoved) {
    if (tapTimer) {
      clearTimeout(tapTimer)
      tapTimer = undefined
      void handleLike()
      return
    }
    tapTimer = setTimeout(() => {
      tapTimer = undefined
      toggleLyricMode()
    }, 260)
  }
}

// —— 进度条拖动 seek：拖动期间只更新本地位置（滑块跟手），松手时才向引擎发起一次 seek ——
// 关键：App 端 BackgroundAudioManager 在 touchmove 里被高频调用 seek() 会让原生播放器卡死
// （进度不再前进、滑块被旧进度拽回），所以手势与媒体 seek 必须解耦。
const dragging = ref(false) // 是否正在拖动进度条
const dragFraction = ref(0) // 拖动位置（0~1），仅拖动期间有效
const dragSeconds = computed(() => trackDuration.value * dragFraction.value)
let seekRect: { left: number; width: number } | null = null // 进度条节点位置缓存
let dragClientX = 0 // 最近一次触点横坐标
let measuring = false // 是否正在测量进度条节点（避免重复查询）

/** 秒数 → 进度百分比（0~100），无总时长时按 0 处理 */
function ratioOf(seconds: number): number {
  const total = trackDuration.value
  if (!total) return 0
  return Math.min(100, Math.max(0, (seconds / total) * 100))
}

/** 按触点横坐标更新拖动位置；节点位置未知时忽略 */
function applyDragPoint(x: number) {
  if (!seekRect || !(seekRect.width > 0)) return
  dragFraction.value = Math.min(1, Math.max(0, (x - seekRect.left) / seekRect.width))
}

/** 测量进度条节点位置；完成后若仍在拖动，按最新触点重算（首次测量可能是异步的） */
function measureSeekTrack() {
  if (measuring) return
  measuring = true
  uni
    .createSelectorQuery()
    .select('.seek-track')
    .boundingClientRect((rect) => {
      measuring = false
      const nodeRect = Array.isArray(rect) ? rect[0] : rect
      if (!nodeRect || typeof nodeRect.left !== 'number' || typeof nodeRect.width !== 'number') return
      seekRect = { left: nodeRect.left, width: nodeRect.width }
      if (dragging.value) applyDragPoint(dragClientX)
    })
    .exec()
}

/** 取触点横坐标（touchstart/touchmove/touchend 的取值字段不同） */
function touchX(event: TouchEvent): number | null {
  const touch = event.changedTouches?.[0] ?? event.touches?.[0]
  return touch ? touch.clientX : null
}

function onSeekStart(event: TouchEvent) {
  if (!trackDuration.value) return
  const x = touchX(event)
  if (x === null) return
  dragging.value = true
  dragClientX = x
  applyDragPoint(x)
  measureSeekTrack()
}

function onSeekMove(event: TouchEvent) {
  if (!dragging.value) return
  const x = touchX(event)
  if (x === null) return
  dragClientX = x
  applyDragPoint(x)
}

/** 松手（或手势中断）：按最终位置跳转一次，避免高频 seek 卡住原生播放器 */
function onSeekEnd() {
  if (!dragging.value) return
  dragging.value = false
  if (trackDuration.value) seek(trackDuration.value * dragFraction.value)
}
</script>

<template>
  <view v-if="state.currentTrack">
    <!-- 底部迷你播放条：点击展开全屏页，内部按钮 @tap.stop 不触发展开 -->
    <view class="now-playing" :style="{ bottom: bottomOffset }">
      <view class="now-progress"><view :style="{ width: `${progress}%` }"></view></view>
      <button class="now-open" :aria-label="t('homePage.playerOpen')" @tap="openPlayer"><view class="now-cover"><CoverArt :size="96" :src="state.currentTrack.cover" :seed="state.currentTrack.title" :rounded="5" :icon-size="16" /></view><view class="now-copy"><text class="now-title">{{ state.currentTrack.title }}</text><text class="now-artist">{{ state.currentTrack.artist }}</text></view></button>
      <button class="now-play" :aria-label="t(state.isPlaying ? 'player.pause' : 'player.play')" @tap="togglePlayback"><Pause v-if="state.isPlaying" :size="21" /><Play v-else :size="21" /></button>
      <button class="now-next" :aria-label="t('player.queue')" @tap="queuePanelVisible = true"><ListMusic :size="20" /></button>
    </view>

    <!-- 全屏播放器弹层：动态背景 + 黑胶封面 / 沉浸歌词 + 频谱 + 控制区。
         immersive 类供竖屏沉浸歌词模式切换；横屏（isLandscape）下由 CSS grid 拆成左栏（全部内容）+ 右栏（歌词），中间拖拽条调比例 -->
    <view v-if="expanded" ref="overlayElRef" class="player-overlay" :class="{ immersive: lyricMode, 'wallpaper-theme': currentTheme === 'custom', 'cover-tinted': !!palette && currentTheme !== 'custom' }" :style="overlayStyleWithRatio">
      <!-- 顶栏：收起 / 歌词模式切换 / 关闭 -->
      <view class="player-topbar">
        <button class="player-icon-button" :aria-label="t('homePage.playerClose')" @tap="expanded = false"><ChevronDown :size="23" /></button>
        <view class="player-top-label">
          <text>{{ t('player.nowPlaying') }}</text>
          <text class="player-context">{{ lyricMode ? t('playback.lyricsMode') : 'Shine Music' }}</text>
        </view>
        <view class="player-top-actions">
          <button v-if="hasTranslation" class="player-translation-toggle" :class="{ active: showTranslation }" :aria-label="showTranslation ? t('player.hideTranslation') : t('player.showTranslation')" :aria-pressed="showTranslation" @tap="showTranslation = !showTranslation">{{ t('player.translationShort') }}</button>
          <button class="player-icon-button" :class="{ active: lyricMode }" :aria-label="t('playback.lyricsMode')" :aria-pressed="lyricMode" @tap="toggleLyricMode"><AlignLeft :size="20" /></button>
        </view>
      </view>

      <!-- 舞台：封面（可手势）+ 曲名信息 + 歌词（竖屏在内，横屏经 display:contents 变为右栏） -->
      <view class="player-stage" :class="{ immersive: lyricMode }">
        <!-- 黑胶封面：播放时旋转；支持左右滑切歌、下滑关闭、单击切歌词、双击收藏。横屏左栏常驻 -->
        <view v-if="!lyricMode || isLandscape" class="player-art-block">
          <view
            class="player-art-wrap"
            @touchstart="onArtTouchStart"
            @touchmove="onArtTouchMove"
            @touchend="onArtTouchEnd"
          >
            <view class="player-disc" :class="{ playing: state.isPlaying }">
              <CoverArt :size="0" eager :src="state.currentTrack.cover" :seed="state.currentTrack.title" :rounded="0" :icon-size="44" />
            </view>
          </view>
          <view class="art-hint">{{ t('playback.gestureHint') }}</view>
        </view>

        <!-- 曲名/艺人 + 收藏（封面模式下显示；横屏左栏常驻） -->
        <view v-if="!lyricMode || isLandscape" class="player-info">
          <view class="player-info-copy">
            <text class="player-song-title">{{ state.currentTrack.title }}</text>
            <text class="player-song-artist">{{ artistAlbumLabel }}</text>
          </view>
        </view>

        <!-- 歌词区：LRC 逐行高亮，沉浸模式下铺满放大；点击行跳转。竖屏在舞台内，横屏经 grid 变成右栏常驻 -->
        <scroll-view
          v-if="state.currentLyric"
          class="lyric-view"
          scroll-y
          :scroll-top="lyricScrollTop"
          :scroll-with-animation="false"
          :show-scrollbar="false"
          @scroll="onLyricScroll"
          @touchstart="onLyricTouchStart"
          @touchend="onLyricTouchEnd"
          @touchcancel="onLyricTouchEnd"
          @wheel="onLyricWheel"
        >
          <!-- 顶部留白：保证第一行也能滚到中间 -->
          <view class="lyric-spacer" :style="{ height: `${lyricPad}px` }"></view>
          <view
            v-for="(line, index) in lyricLines"
            :key="index"
            :id="`lyric-line-${index}`"
            class="lyric-line"
            :class="[
              {
                active: index === activeLyricIndex,
                clickable: line.time >= 0,
                flash: index === previewIndex,
              },
              lyricDistanceClass(index),
            ]"
            :style="lyricSweepStyle(index)"
            @tap="onLyricLineTap(line, index)"
          >
            <text class="lyric-original">{{ line.text }}</text>
            <text v-if="showTranslation && line.translatedText" class="lyric-translation">{{ line.translatedText }}</text>
          </view>
          <view v-if="standaloneTranslation" class="lyric-translation-section">
            <text class="lyric-translation-title">{{ t('player.translationUnsynced') }}</text>
            <text class="lyric-translation-copy">{{ standaloneTranslation }}</text>
          </view>
          <!-- 底部留白：保证最后一行也能滚到中间 -->
          <view class="lyric-spacer" :style="{ height: `${lyricPad}px` }"></view>
        </scroll-view>
        <view v-else class="lyric-empty">{{ t('player.noLyrics') }}</view>
      </view>


      <!-- 进度条：touchstart/touchmove 拖动跟手，touchend 时一次性 seek -->
      <view class="seek-area">
        <view class="seek-track" role="slider" tabindex="0" :aria-label="t('homePage.playerSeek')" :aria-valuenow="Math.round(state.currentTime)" :aria-valuemin="0" :aria-valuemax="trackDuration" @keydown.left.prevent="seek(Math.max(0, state.currentTime - 5))" @keydown.right.prevent="seek(Math.min(trackDuration, state.currentTime + 5))" @touchstart="onSeekStart" @touchmove="onSeekMove" @touchend="onSeekEnd" @touchcancel="onSeekEnd">
          <view :style="{ width: `${progress}%` }"></view>
          <view class="seek-knob" :style="{ left: `${progress}%` }"></view>
        </view>
        <view class="seek-times"><text>{{ elapsedLabel }}</text><text>{{ durationLabel }}</text></view>
      </view>

      <!-- 播放控制：播放模式（单按钮三态）/ 上一首 / 播放暂停 / 下一首 / 收藏 -->
      <view class="player-controls">
        <button class="control-secondary" :class="{ active: state.playMode !== 'order' }" :aria-label="t('homePage.playerMode')" @tap="cyclePlayMode">
          <ListOrdered v-if="state.playMode === 'order'" :size="22" />
          <Shuffle v-else-if="state.playMode === 'shuffle'" :size="22" />
          <Repeat1 v-else :size="22" />
        </button>
        <button class="control-skip" :aria-label="t('player.prev')" @tap="previousTrack"><SkipBack :size="24" fill="currentColor" /></button>
        <button class="control-play" :aria-label="t(state.isPlaying ? 'player.pause' : 'player.play')" @tap="togglePlayback">
          <Pause v-if="state.isPlaying" :size="27" fill="currentColor" />
          <Play v-else :size="27" fill="currentColor" />
        </button>
        <button class="control-skip" :aria-label="t('player.next')" @tap="nextTrack"><SkipForward :size="24" fill="currentColor" /></button>
        <button class="control-secondary" :class="{ liked }" :aria-label="t(liked ? 'trackRow.removeFavorite' : 'trackRow.addFavorite')" :aria-pressed="liked" @tap="handleLike">
          <Heart :size="21" :fill="liked ? 'currentColor' : 'none'" />
        </button>
      </view>

      <!-- 评论 / 播放列表 / 加歌单 / 音效 / 不感兴趣：音效仅 H5（Web Audio）可用时展示 -->
      <view class="player-extra">
        <button class="extra-button extra-button--primary" @tap="openComments"><MessageSquare :size="17" /><text>{{ t('player.comments') }}</text></button>
        <button class="extra-button" @tap="queuePanelVisible = true"><ListMusic :size="17" /><text>{{ t('player.queue') }}</text></button>
        <button class="extra-button" :aria-expanded="moreActionsVisible" @tap="moreActionsVisible = !moreActionsVisible">{{ moreActionsVisible ? t('comments.collapse') : t('homePage.more') }}</button>
      </view>
      <view v-if="moreActionsVisible" class="player-extra">
        <view class="extra-button" @tap="addToPlaylist"><ListPlus :size="17" /><text>{{ t('player.addToPlaylist') }}</text></view>
        <view v-if="state.eqSupported" class="extra-button" :class="{ active: state.eqPreset !== 'flat' }" @tap="eqPanelVisible = true">
          <SlidersHorizontal :size="17" /><text>{{ t('player.eq') }} · {{ eqPresetName }}</text>
        </view>
        <view class="extra-button" @tap="markNotInterested"><Ban :size="17" /><text>{{ t('playback.notInterested') }}</text></view>
      </view>

      <view v-if="state.audioError" class="audio-notice">{{ t('playback.audioUnavailable') }}</view>

      <!-- 横屏拖拽条：调整左右分栏比例（左栏占 splitRatio，竖屏/沉浸歌词不显示）；双击复位 55/45 -->
      <view
        v-if="isLandscape && !lyricMode"
        class="player-resizer"
        :style="{ left: `${splitRatio * 100}%` }"
        @touchstart="onResizerStart"
        @touchmove="onResizerMove"
        @touchend="onResizerEnd"
        @touchcancel="onResizerEnd"
      >
        <view class="resizer-handle"></view>
      </view>
    </view>

    <!-- 播放队列面板（底部抽屉） -->
    <view v-if="queuePanelVisible" class="eq-sheet-mask" @tap="queuePanelVisible = false">
      <view class="eq-sheet queue-sheet" @tap.stop>
        <view class="eq-sheet-head">
          <text class="eq-sheet-title">{{ t('player.queueTitle', { count: state.queue.length }) }}</text>
          <view class="eq-sheet-close" @tap="queuePanelVisible = false"><X :size="20" /></view>
        </view>
        <scroll-view scroll-y class="queue-scroll">
          <view
            v-for="(track, index) in state.queue"
            :key="track.id"
            class="queue-item"
            :class="{ current: index === state.queueIndex }"
            @tap="playAt(index)"
          >
            <text class="queue-index">{{ index === state.queueIndex ? '▶' : index + 1 }}</text>
            <view class="queue-copy">
              <text class="queue-title">{{ track.title }}</text>
              <text class="queue-artist">{{ track.artist }}</text>
            </view>
          </view>
        </scroll-view>
      </view>
    </view>

    <!-- 音效预设选择弹层（底部抽屉） -->
    <view v-if="eqPanelVisible" class="eq-sheet-mask" @tap="eqPanelVisible = false">
      <view class="eq-sheet" @tap.stop>
        <view class="eq-sheet-head">
          <text class="eq-sheet-title">{{ t('player.eq') }}</text>
          <view class="eq-sheet-close" @tap="eqPanelVisible = false"><X :size="20" /></view>
        </view>
        <view class="eq-grid">
          <view
            v-for="p in EQ_PRESETS"
            :key="p.id"
            class="eq-chip"
            :class="{ active: state.eqPreset === p.id }"
            @tap="pickEqPreset(p.id)"
          >{{ t('player.eqPresets.' + p.id) }}</view>
        </view>
      </view>
    </view>
  </view>
</template>

<style lang="scss" scoped>
/* 播放器：迷你条毛玻璃 + 全屏动态背景 + 黑胶旋转 + 律动频谱 + 沉浸歌词 */
.now-playing { position: fixed; z-index: 4; right: 20rpx; bottom: calc(env(safe-area-inset-bottom) + 132rpx); left: 20rpx; display: flex; align-items: center; height: 104rpx; gap: 17rpx; padding: 13rpx 18rpx; border: 1rpx solid var(--sm-border-strong); border-radius: 20rpx; background: var(--sm-surface-3); -webkit-backdrop-filter: blur(20px); backdrop-filter: blur(20px); box-shadow: 0 12rpx 34rpx var(--sm-art-shadow); }
.now-progress { position: absolute; top: 0; right: 20rpx; left: 20rpx; height: 3rpx; overflow: hidden; border-radius: 2rpx; background: var(--sm-border); }
.now-progress view { height: 100%; background: var(--sm-accent-grad); }
.now-cover { flex: none; width: 70rpx; height: 70rpx; border-radius: 13rpx; overflow: hidden; background: var(--sm-surface-3); }
.now-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 6rpx; }
.now-title { overflow: hidden; color: var(--sm-text); font-size: 19rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.now-artist { color: var(--sm-text-2); font-size: 16rpx; }
.now-live { display: grid; place-items: center; width: 34rpx; }
.mini-eq { display: flex; align-items: flex-end; gap: 3rpx; height: 26rpx; }
.mini-eq view { width: 4rpx; height: 100%; border-radius: 2rpx; background: var(--sm-accent); transform-origin: bottom; animation: eq .8s ease-in-out infinite; }
.mini-eq view:nth-child(2) { animation-duration: 1.05s; animation-delay: .12s; }
.mini-eq view:nth-child(3) { animation-duration: .7s; animation-delay: .24s; }
.mini-eq.paused view { animation-play-state: paused; transform: scaleY(.35); opacity: .4; }
.now-play, .now-next { display: grid; place-items: center; width: 46rpx; height: 50rpx; color: var(--sm-text); }

.player-overlay { position: fixed; z-index: 10; inset: 0; display: flex; flex-direction: column; padding: calc(env(safe-area-inset-top) + 25rpx) 44rpx calc(env(safe-area-inset-bottom) + 24rpx); background: var(--sm-page-bg); animation: rise-in .28s ease-out; transition: background .6s ease; }
.player-topbar { display: flex; flex: none; align-items: center; justify-content: space-between; }
.player-icon-button { display: grid; place-items: center; width: 52rpx; height: 52rpx; color: var(--sm-text-2); }
.player-icon-button.active { color: var(--sm-accent); }
.player-top-label { display: flex; flex-direction: column; align-items: center; gap: 5rpx; color: var(--sm-text); font-size: 18rpx; font-weight: 700; }
.player-context { color: var(--sm-text-2); font-size: 15rpx; font-weight: 400; }

.player-stage { display: flex; flex: 1 1 auto; min-height: 0; flex-direction: column; overflow: hidden; }
.player-stage.immersive { justify-content: center; }

/* 黑胶封面 */
.player-art-block { display: flex; flex: none; flex-direction: column; align-items: center; margin-top: 20rpx; }
.player-art-wrap { position: relative; width: min(56vw, 400rpx); aspect-ratio: 1; }
.player-disc { position: relative; width: 100%; height: 100%; border-radius: 50%; overflow: hidden; background: var(--sm-surface-3); box-shadow: 0 24rpx 60rpx var(--sm-art-shadow), inset 0 0 0 10rpx var(--sm-border-strong), inset 0 0 0 22rpx var(--sm-bg-soft); animation: spin 22s linear infinite; animation-play-state: paused; }
.player-disc.playing { animation-play-state: running; }
.player-disc :deep(image), .player-disc :deep(img) { width: 100%; height: 100%; }
.disc-hole { position: absolute; top: 50%; left: 50%; width: 12%; height: 12%; border: 3rpx solid var(--sm-border-strong); border-radius: 50%; background: var(--sm-surface-3); transform: translate(-50%, -50%); box-shadow: inset 0 2rpx 6rpx rgba(0,0,0,0.12), 0 0 0 2rpx var(--sm-bg-soft); }
.art-sticker { position: absolute; right: 8rpx; bottom: 8rpx; display: flex; align-items: center; gap: 7rpx; padding: 9rpx 13rpx; border-radius: 30rpx; background: var(--sm-overlay-ink); color: var(--sm-text); font-family: 'DM Sans', sans-serif; font-size: 12rpx; font-weight: 700; -webkit-backdrop-filter: blur(10px); backdrop-filter: blur(10px); }
.art-hint { margin-top: 16rpx; color: var(--sm-text-3); font-size: 14rpx; text-align: center; }

.player-info { display: flex; flex: none; align-items: center; justify-content: space-between; gap: 16rpx; margin-top: 30rpx; }
.player-info-copy { display: flex; min-width: 0; flex-direction: column; }
.player-song-title { display: block; overflow: hidden; color: var(--sm-text); font-size: 32rpx; font-weight: 700; text-overflow: ellipsis; white-space: nowrap; }
.player-song-artist { display: block; overflow: hidden; margin-top: 9rpx; color: var(--sm-text-2); font-size: 18rpx; text-overflow: ellipsis; white-space: nowrap; }
.player-like { display: grid; place-items: center; width: 55rpx; height: 55rpx; color: var(--sm-text-2); }
.player-like.liked, .control-secondary.liked { color: var(--sm-danger); }

/* 歌词 */
.lyric-view { flex: 1 1 auto; min-height: 0; margin-top: 20rpx; padding: 0 6rpx; overflow: hidden; overflow-anchor: none; border: 1px solid var(--sm-border); border-radius: 18rpx; background: var(--sm-surface-2); -webkit-backdrop-filter: blur(var(--sm-blur)); backdrop-filter: blur(var(--sm-blur)); }
.lyric-view :deep(.uni-scroll-view) { scroll-behavior: smooth; }
.player-stage.immersive .lyric-view { margin-top: 0; }
.lyric-spacer { width: 100%; }
/* --lyric-sweep：当前行扫光位置，由组件按行内播放进度内联覆盖，其余行保持 0% */
.lyric-line { --lyric-sweep: 0%; padding: 10rpx 0; color: var(--sm-text-3); font-size: 17rpx; line-height: 1.7; text-align: center; transition: color .3s, transform .3s, opacity .3s; }
.lyric-line.active { color: var(--sm-text); font-size: 20rpx; font-weight: 700; text-shadow: 0 0 18rpx var(--sm-accent-glow); transform: scale(1.04); }
.lyric-original { display: block; white-space: pre-line; }
.lyric-translation { display: block; margin-top: 3rpx; color: var(--sm-text-3); font-size: .74em; font-weight: 400; line-height: 1.65; white-space: pre-line; text-shadow: none; }
.lyric-line.active .lyric-translation { color: var(--sm-text-2); }
.lyric-translation-section { margin: 24rpx 0; padding: 18rpx; border-radius: 14rpx; background: var(--sm-surface-2); color: var(--sm-text-2); }
.lyric-translation-title { display: block; margin-bottom: 12rpx; color: var(--sm-text-3); font-size: 13rpx; }
.lyric-translation-copy { display: block; font-size: 16rpx; line-height: 1.8; white-space: pre-line; }
.player-top-actions { display: flex; align-items: center; gap: 8rpx; }
.player-translation-toggle { display: flex; align-items: center; justify-content: center; min-width: 40px; min-height: 40px; margin: 0; padding: 0 9rpx; border: 1px solid var(--sm-border); border-radius: 9rpx; background: transparent; color: var(--sm-text-3); font-size: 13px; line-height: 1; }
.player-translation-toggle.active { color: var(--sm-accent); border-color: var(--sm-accent); background: var(--sm-accent-soft); }
.player-translation-toggle::after { border: 0; }
.player-stage.immersive .lyric-line { padding: 16rpx 0; font-size: 22rpx; }
.player-stage.immersive .lyric-line.active { color: var(--sm-accent); font-size: 32rpx; text-shadow: 0 0 28rpx var(--sm-accent-glow); transform: scale(1.06); }
.lyric-line.clickable { cursor: pointer; }
.lyric-line.clickable:active { opacity: .6; }
/* 点击行的一次性高亮反馈（跳转后 600ms 内淡出） */
.lyric-line.flash { animation: lyric-flash .6s ease-out; border-radius: 10rpx; }
.lyric-empty { margin-top: 26rpx; padding: 30rpx 0; color: var(--sm-text-3); font-size: 16rpx; text-align: center; }
.player-stage.immersive .lyric-empty { margin-top: 0; }

/* 律动频谱条 */
.visualizer { display: flex; flex: none; align-items: flex-end; justify-content: center; gap: 4rpx; height: 56rpx; margin-top: 22rpx; }
.vbar { width: 5rpx; border-radius: 3rpx; background: var(--sm-accent-grad); transform-origin: bottom; animation: eq 1s ease-in-out infinite; }
.visualizer.paused .vbar { animation-play-state: paused; opacity: .35; }

/* 进度条 */
.seek-area { flex: none; margin-top: 30rpx; }
.seek-track { position: relative; height: 24rpx; touch-action: none; }
.seek-track::before { content: ''; position: absolute; top: 9rpx; right: 0; left: 0; height: 5rpx; border-radius: 4rpx; background: var(--sm-border-strong); }
.seek-track > view:first-child { position: absolute; top: 9rpx; left: 0; height: 5rpx; border-radius: 4rpx; background: var(--sm-accent-grad); }
.seek-knob { position: absolute; top: 50%; width: 15rpx; height: 15rpx; border: 3rpx solid var(--sm-bg); border-radius: 50%; background: var(--sm-accent); box-shadow: 0 0 14rpx var(--sm-accent); transform: translate(-50%, -50%); }
.seek-times { display: flex; justify-content: space-between; margin-top: 10rpx; color: var(--sm-text-2); font-family: 'DM Sans', sans-serif; font-size: 15rpx; }

/* 控制区 */
.player-controls { display: flex; flex: none; align-items: center; justify-content: space-between; margin-top: 24rpx; }
.control-secondary, .control-skip { display: grid; place-items: center; width: 52rpx; height: 60rpx; color: var(--sm-text-2); }
.control-secondary { border-radius: 18rpx; transition: color .18s ease, background .18s ease, box-shadow .18s ease; }
.control-secondary.active { color: var(--sm-accent); background: var(--sm-accent-soft); box-shadow: 0 0 0 2rpx var(--sm-accent-soft-border); }
.control-skip { color: var(--sm-text); }
.control-play { display: grid; place-items: center; width: 88rpx; height: 88rpx; border-radius: 50%; background: var(--sm-hero-ink-bg); color: var(--sm-hero-ink); box-shadow: 0 10rpx 30rpx var(--sm-accent-glow); }
.player-extra { display: flex; flex: none; flex-wrap: wrap; justify-content: center; gap: 16rpx; margin-top: 22rpx; }
.extra-button { display: flex; align-items: center; gap: 9rpx; padding: 15rpx 30rpx; border: 1rpx solid var(--sm-border-strong); border-radius: var(--sm-radius-pill); background: var(--sm-surface-2); color: var(--sm-text); font-size: 19rpx; font-weight: 700; box-shadow: 0 6rpx 16rpx var(--sm-shadow-sm); }
.extra-button.active { border-color: var(--sm-accent); color: var(--sm-accent); background: var(--sm-accent-soft); }
.extra-button--primary { border-color: var(--sm-accent-soft-border); color: var(--sm-accent); background: var(--sm-accent-soft); }
.extra-button:active { opacity: .6; }
.audio-notice { margin-top: 12rpx; color: var(--sm-danger); font-size: 16rpx; text-align: center; }

/* 音效预设选择底部抽屉 */
.eq-sheet-mask { position: fixed; z-index: 11; inset: 0; display: flex; align-items: flex-end; background: rgba(0, 0, 0, .45); -webkit-backdrop-filter: blur(4px); backdrop-filter: blur(4px); animation: fade-in .2s ease-out; }
.eq-sheet { display: flex; flex-direction: column; width: 100%; max-height: 85vh; overflow-y: auto; padding: 34rpx 40rpx calc(env(safe-area-inset-bottom) + 36rpx); border: 1px solid var(--sm-border); border-radius: 32rpx 32rpx 0 0; background: var(--sm-bg-soft); animation: slide-up 280ms cubic-bezier(.2,.8,.2,1); }
.eq-sheet-head { display: flex; align-items: center; justify-content: space-between; margin-bottom: 26rpx; }
.eq-sheet-title { color: var(--sm-text); font-size: 22rpx; font-weight: 700; }
.eq-sheet-close { display: grid; place-items: center; width: 48rpx; height: 48rpx; color: var(--sm-text-2); }
.eq-grid { display: grid; grid-template-columns: repeat(3, 1fr); gap: 16rpx; }
.eq-chip { display: grid; place-items: center; padding: 22rpx 0; border: 1rpx solid var(--sm-border); border-radius: 16rpx; background: var(--sm-surface); color: var(--sm-text-2); font-size: 18rpx; font-weight: 600; transition: border-color .18s ease, color .18s ease, background .18s ease; }
.eq-chip.active { border-color: var(--sm-accent); color: var(--sm-accent); background: var(--sm-accent-soft); box-shadow: 0 0 0 2rpx var(--sm-accent-soft-border); }
.eq-chip:active { opacity: .7; }

/* 播放队列面板 */
.queue-sheet { max-height: 72vh; }
.queue-scroll { max-height: 60vh; }
.queue-item { display: flex; align-items: center; gap: 20rpx; padding: 24rpx 16rpx; border-radius: 16rpx; }
.queue-item + .queue-item { border-top: 1rpx solid var(--sm-divider); }
.queue-item.current { background: var(--sm-accent-soft); }
.queue-index { flex: none; width: 44rpx; text-align: center; color: var(--sm-text-3); font-size: 19rpx; font-weight: 700; }
.queue-item.current .queue-index { color: var(--sm-accent); }
.queue-copy { display: flex; flex: 1; min-width: 0; flex-direction: column; gap: 4rpx; }
.queue-title { overflow: hidden; color: var(--sm-text); font-size: 21rpx; font-weight: 600; text-overflow: ellipsis; white-space: nowrap; }
.queue-item.current .queue-title { color: var(--sm-accent); }
.queue-artist { color: var(--sm-text-2); font-size: 17rpx; }

@keyframes fade-in { from { opacity: 0; } to { opacity: 1; } }
@keyframes slide-up { from { transform: translateY(100%); } to { transform: translateY(0); } }

@keyframes spin { to { transform: rotate(360deg); } }
@keyframes eq { 0%, 100% { transform: scaleY(.25); } 50% { transform: scaleY(1); } }
@keyframes rise-in { from { opacity: 0; transform: translateY(18px); } to { opacity: 1; transform: translateY(0); } }
/* #ifdef H5 */
@media (min-width: 700px) {
  .now-playing { right: max(20rpx, calc((100vw - 680px) / 2)); left: max(20rpx, calc((100vw - 680px) / 2)); }
  .player-overlay { max-width: 720px; margin: 0 auto; }
}
/* #endif */

/* 横屏 / 折叠屏展开态双栏布局（参考网易云 Pad 版 / QQ 音乐横屏 / Apple Music 双栏播放器的通行范式）：
   左栏 = 黑胶封面 + 曲目信息 + 频谱 + 进度 + 传输控制 + 操作图标行；
   右栏 = 歌词面板常驻（左对齐、大行距、毛玻璃卡片），与竖屏“封面/歌词二选一、居中沉浸”形成真正的形态差异；
   队列/音效抽屉横屏下从底部弹层改为右侧滑入面板。
   横屏下 rpx 以横屏宽度为基准整体放大，故控制/文字尺寸全部改用 px 显式约束。
   触屏宽视口（折叠屏展开竖持、平板竖屏）同样启用双栏；桌面浏览器保持横屏启用。 */
@media (orientation: landscape) and (min-width: 560px),
       (hover: none) and (pointer: coarse) and (min-width: 560px) and (min-aspect-ratio: 2/3) {
  /* 迷你播放条与横屏内容栏（720px）对齐，不铺满两侧 */
  .now-playing {
    right: max(20rpx, calc((100vw - 680px) / 2));
    left: max(20rpx, calc((100vw - 680px) / 2));
  }
  .player-overlay {
    display: grid;
    grid-template-columns: minmax(0, 11fr) minmax(0, 9fr);
    grid-template-rows: auto minmax(0, 1fr) auto auto auto auto auto;
    grid-template-areas:
      'top top'
      'art lyric'
      'info lyric'
      'vis lyric'
      'seek lyric'
      'ctrl lyric'
      'extra lyric';
    column-gap: 28px;
    max-width: 1080px;
    margin: 0 auto;
    padding: calc(env(safe-area-inset-top) + 10px) 36px calc(env(safe-area-inset-bottom) + 14px);
  }
  .player-topbar { grid-area: top; }
  .player-top-label { gap: 2px; font-size: 14px; }
  .player-context { font-size: 12px; }

  /* stage 退化为透传，其子元素（封面/信息/歌词）直接成为网格项，分到左右两栏 */
  .player-stage { display: contents; }

  /* —— 左栏：黑胶封面 —— */
  .player-art-block { align-items: center; grid-area: art; justify-content: center; margin-top: 0; }
  .player-art-wrap { width: min(32vh, 28vw, 300px); }
  .disc-hole { border-width: 4px; }
  .art-sticker { gap: 5px; padding: 6px 10px; font-size: 10px; }
  .art-hint { display: none; } /* 横屏空间紧凑：手势提示隐藏（手势本身仍可用） */

  /* —— 左栏：曲目信息 —— */
  .player-info { grid-area: info; gap: 12px; margin-top: 14px; padding: 0 2px; }
  .player-song-title { font-size: 21px; }
  .player-song-artist { margin-top: 5px; font-size: 13px; }
  .player-like { width: 38px; height: 38px; }

  /* —— 左栏：频谱 + 进度 + 传输控制 —— */
  .visualizer { grid-area: vis; gap: 3px; height: 26px; margin-top: 10px; }
  .vbar { width: 4px; }
  .seek-area { grid-area: seek; margin-top: 10px; }
  .seek-times { margin-top: 5px; font-size: 12px; }
  .player-controls { width: 100%; max-width: 430px; margin: 10px auto 0; }
  .control-secondary, .control-skip { width: 44px; height: 48px; }
  .control-play { width: 62px; height: 62px; }

  /* —— 左栏：操作胶囊收成纯图标圆钮，省横向空间 —— */
  .player-extra { grid-area: extra; gap: 12px; margin-top: 10px; }
  .extra-button { justify-content: center; width: 42px; height: 42px; padding: 0; border-radius: 50%; }
  .extra-button text { display: none; }
  .audio-notice { grid-column: 1 / -1; margin-top: 8px; font-size: 12px; }

  /* —— 右栏：歌词面板常驻（A 诗页：静默毛玻璃 + 上下渐隐遮罩） —— */
  .lyric-view, .lyric-empty { grid-area: lyric; }
  .lyric-view {
    margin-top: 0; padding: 0 18px;
    border: 1px solid var(--sm-border);
    border-radius: 20px;
    background: var(--sm-surface-2);
    -webkit-backdrop-filter: blur(16px);
    backdrop-filter: blur(16px);
    -webkit-mask-image: linear-gradient(to bottom, transparent 0, #000 13%, #000 87%, transparent 100%);
    mask-image: linear-gradient(to bottom, transparent 0, #000 13%, #000 87%, transparent 100%);
  }
  .lyric-line { padding: 7px 0 7px 10px; text-align: left; font-size: 15px; line-height: 1.9; transform: none; }
  /* 距离分级：越远离当前行越淡，形成诗页纵深 */
  .lyric-line.dist-1 { opacity: .62; }
  .lyric-line.dist-2 { opacity: .4; }
  .lyric-line.dist-3 { opacity: .26; }
  .lyric-line.dist-far { opacity: .16; }
  /* B 扫光：当前行文字由 accent 逐渐扫成正文色（位置由行内进度驱动） */
  .lyric-line.active {
    position: relative;
    font-size: 19px;
    font-weight: 800;
    text-shadow: none;
    transform: none;
    opacity: 1;
  }
  .lyric-line.active .lyric-original {
    background-image: linear-gradient(
      90deg,
      var(--sm-accent) 0,
      var(--sm-accent) var(--lyric-sweep),
      var(--sm-text) var(--lyric-sweep),
      var(--sm-text) 100%
    );
  }
  /* A 的左光条 */
  .lyric-line.active::before {
    content: '';
    position: absolute;
    top: 50%; left: 0;
    width: 3px; height: 1.15em;
    border-radius: 2px;
    background: var(--sm-accent);
    box-shadow: 0 0 10px var(--sm-accent-glow);
    transform: translateY(-50%);
  }
  @supports ((-webkit-background-clip: text) or (background-clip: text)) {
    .lyric-line.active .lyric-original,
    .player-stage.immersive .lyric-line.active .lyric-original {
      -webkit-background-clip: text;
      background-clip: text;
      color: transparent;
    }
  }
  /* 不支持文字裁切的旧 webview：保持纯色，不出现透明字 */
  @supports not ((-webkit-background-clip: text) or (background-clip: text)) {
    .lyric-line.active .lyric-original { background-image: none; color: var(--sm-accent); }
    .player-stage.immersive .lyric-line.active .lyric-original { background-image: none; color: var(--sm-accent); }
  }
  .player-stage.immersive .lyric-line { padding: 10px 0; text-align: center; font-size: 16px; }
  .player-stage.immersive .lyric-line.active { font-size: 22px; text-shadow: none; }
  .lyric-empty { align-self: center; margin-top: 0; font-size: 14px; }

  /* —— 横屏沉浸歌词：左栏隐藏（v-if），歌词升为全幅主区 —— */
  .player-overlay.immersive {
    grid-template-columns: minmax(0, 1fr);
    grid-template-rows: auto minmax(0, 1fr) auto auto auto auto;
    grid-template-areas:
      'top'
      'lyric'
      'vis'
      'seek'
      'ctrl'
      'extra';
  }
  .player-overlay.immersive .lyric-view { padding: 0; border: 0; background: transparent; -webkit-backdrop-filter: none; backdrop-filter: none; }
  .player-overlay.immersive .player-art-block,
  .player-overlay.immersive .player-info { display: none; }
  .player-overlay.immersive .lyric-line { text-align: center; }
  .player-overlay.immersive .lyric-line.active::before { display: none; } /* 居中态不需要左光条 */
  .player-overlay.immersive .player-controls { max-width: 560px; }

  /* —— 横屏分栏拖拽条：定位于左右栏交界（left 由 splitRatio 内联驱动），竖屏/沉浸态由 v-if 隐藏 —— */
  .player-resizer {
    position: absolute;
    top: 56px;
    bottom: 12px;
    z-index: 6;
    display: flex;
    align-items: center;
    justify-content: center;
    width: 44px;
    transform: translateX(-50%);
    touch-action: none;
  }
  .resizer-handle {
    position: relative;
    width: 4px;
    height: 64px;
    border-radius: 3px;
    background: var(--sm-border-strong);
    transition: background .18s ease, box-shadow .18s ease, height .18s ease;
  }
  /* 把手上下端点小圆帽，暗示可拖拽 */
  .resizer-handle::before,
  .resizer-handle::after {
    content: '';
    position: absolute;
    left: 50%;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--sm-border-strong);
    transform: translateX(-50%);
    transition: background .18s ease;
  }
  .resizer-handle::before { top: -12px; }
  .resizer-handle::after { bottom: -12px; }
  .player-resizer:active .resizer-handle {
    height: 88px;
    background: var(--sm-accent);
    box-shadow: 0 0 14px var(--sm-accent-glow);
  }
  .player-resizer:active .resizer-handle::before,
  .player-resizer:active .resizer-handle::after { background: var(--sm-accent); }

  /* —— 横屏队列/音效抽屉：底部弹层 → 右侧滑入面板 —— */
  .eq-sheet-mask { align-items: stretch; justify-content: flex-end; }
  .eq-sheet {
    width: min(420px, 58vw); height: 100%; max-height: none;
    padding: 24px 26px calc(env(safe-area-inset-bottom) + 24px);
    border-radius: 24px 0 0 24px;
    animation: slide-in-right .26s ease-out;
  }
  .queue-sheet { max-height: none; }
  .queue-scroll { flex: 1 1 auto; max-height: none; }
}

/* 横屏且高度很矮（手机横持 390~420px）：左栏按可用高度再收一档，
   否则黑胶封面会顶出 art 行、与顶部栏重叠并被裁掉一截。 */
@media (orientation: landscape) and (max-height: 480px) {
  .player-art-wrap { width: min(25vh, 22vw, 220px); }
  /* 黑胶缩到 100px 左右时贴纸会盖住半个封面，直接隐藏 */
  .art-sticker { display: none; }
  .player-info { margin-top: 8px; gap: 8px; }
  .player-song-title { font-size: 18px; }
  .player-song-artist { margin-top: 3px; font-size: 12px; }
  .visualizer { height: 22px; margin-top: 6px; }
  .seek-area { margin-top: 6px; }
  .player-controls { margin-top: 6px; max-width: 380px; }
  .control-play { width: 54px; height: 54px; }
  .control-secondary, .control-skip { width: 40px; height: 44px; }
  .player-extra { margin-top: 6px; gap: 10px; }
  .extra-button { width: 38px; height: 38px; }
  /* 矮横屏可视行数少：歌词整体再收一档，避免一屏只剩两三行 */
  .lyric-line { padding: 5px 0 5px 10px; font-size: 13px; line-height: 1.75; }
  .lyric-line.active { font-size: 17px; }
}

@keyframes slide-in-right { from { transform: translateX(100%); } to { transform: translateX(0); } }
@keyframes lyric-flash { 0% { background: var(--sm-accent-soft); } 100% { background: transparent; } }
@media (min-width: 960px) {
  .now-playing { right: max(40px, calc((100vw - 960px) / 2)); left: max(40px, calc((100vw - 960px) / 2)); bottom: 108px; height: 72px; border-radius: 20px; background: var(--sm-bg-soft); }
  .now-title { font-size: 16px; } .now-artist { font-size: 13px; }
  .player-overlay { max-width: 1120px; padding: 32px 48px; }
  .player-art-wrap { width: min(36vh, 320px); }
  .player-song-title { font-size: 28px; }
}
.player-icon-button, .player-like, .eq-sheet-close { min-width: 40px; min-height: 40px; border-radius: 50%; }
.control-play { background: var(--sm-accent); color: var(--sm-accent-ink); box-shadow: var(--sm-shadow-sm); }
/* Compact independent mini player and quiet square artwork. */
button { margin: 0; padding: 0; background: transparent; color: inherit; line-height: 1.5; }
button::after { border: 0; }
button:focus-visible, [role='slider']:focus-visible { outline: 2px solid var(--sm-accent); outline-offset: 3px; }
.now-playing { left: 20px; right: 20px; height: 56px; box-sizing: border-box; padding: 8px 10px; gap: 8px; border-radius: 10px; background: var(--sm-surface); border: 1px solid var(--sm-border-strong); box-shadow: none; }
.now-open { display: flex; align-items: center; gap: 12px; min-width: 0; flex: 1; text-align: left; }
.now-cover { width: 36px; height: 36px; border-radius: 5px; flex: none; }
.now-copy { flex: 1; min-width: 0; }
.now-title { font-size: 12px; }
.now-artist { margin-top: 3px; font-size: 10px; }
.now-play, .now-next { display: grid; place-items: center; width: 36px; height: 36px; flex: none; background: transparent; color: var(--sm-text); }
.now-progress { top: auto; bottom: 0; left: 10px; right: 10px; height: 2px; }
.player-overlay { background: var(--sm-page-bg); color: var(--sm-text); overflow-y: auto; animation: rise-in 260ms cubic-bezier(.2,.85,.25,1.05); }
.player-overlay.wallpaper-theme .lyric-view { background: rgba(9,11,15,.56); border-color: rgba(255,255,255,.2); }
.player-overlay.cover-tinted { --sm-bg: #262e2b; --sm-bg-soft: #303a35; --sm-text: #f0efe7; --sm-text-2: #b2bcb1; --sm-text-3: #a0ad9f; --sm-accent: #e5b7a2; --sm-accent-ink: #262e2b; --sm-surface: #354039; --sm-surface-2: rgba(255,255,255,.08); --sm-surface-3: #465148; --sm-border: #536056; --sm-danger: #ef977f; --sm-art-shadow: #0005; }
.player-disc { border-radius: 8px; animation: none; box-shadow: 0 20px 48px #0004; }
.player-song-title { white-space: normal; overflow-wrap: anywhere; font-size: 24px; }
.control-play { background: var(--sm-accent); color: var(--sm-accent-ink); width: 64px; height: 64px; }
.player-controls { gap: 12px; }
.art-hint { font-size: 10px; opacity: .7; }
@media(min-width:800px) { .now-playing { left: max(24px, calc((100vw - 892px) / 2)); right: max(24px, calc((100vw - 892px) / 2)); } }
/* 手机竖屏：封面按屏高收放，歌词占满控制区上方的剩余空间。宽屏双栏沿用上面的网格。 */
@media (orientation: portrait) and (max-width: 559px),
       (orientation: portrait) and (max-aspect-ratio: 0.665) {
  .player-overlay { box-sizing: border-box; padding: calc(env(safe-area-inset-top) + 20px) 24px calc(env(safe-area-inset-bottom) + 20px); overflow: hidden; }
  .player-stage { flex: 1 1 0; min-height: 0; overflow: hidden; }
  .player-art-block { margin-top: 10px; }
  .player-art-wrap { width: min(56vw, 21vh, 210px); }
  .art-hint { display: none; }
  .player-info { margin-top: 8rpx; }
  .lyric-view, .player-stage.immersive .lyric-view { box-sizing: border-box; flex: 1 1 0; height: 0; min-height: 0; width: 100%; margin-top: 12px; padding: 0 6px; }
  .player-stage.immersive .lyric-view { margin-top: 8px; }
  .lyric-line { padding: 6px 0; font-size: 13px; line-height: 1.65; }
  .lyric-line.active { font-size: 15px; transform: none; }
  .player-stage.immersive .lyric-line { padding: 10px 0; font-size: 16px; }
  .player-stage.immersive .lyric-line.active { font-size: 22px; transform: none; }
  .lyric-original, .lyric-translation { overflow-wrap: anywhere; }
  .player-info, .seek-area, .player-controls { width: min(100%, 380px); margin-left: auto; margin-right: auto; box-sizing: border-box; }
}
@media (max-height: 740px) and (orientation: portrait) {
  .player-art-wrap { width: min(50vw, 20vh, 150px); }
  .player-art-block { margin-top: 7px; }
  .player-controls { margin-top: 14rpx; }
  .control-play { width: 56px; height: 56px; }
  .player-extra { margin-top: 14rpx; }
}
@media(min-width:960px) and (orientation:landscape) and (max-height:480px) { .player-art-wrap { width: min(25vh, 22vw, 220px); } }
@media(prefers-reduced-motion:reduce) { .player-overlay, .player-disc, .mini-eq view { animation: none; transition: none; } .lyric-view :deep(.uni-scroll-view) { scroll-behavior: auto; } }
</style>
