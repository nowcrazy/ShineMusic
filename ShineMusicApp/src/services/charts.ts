import type { ApiChart, ApiChartsResponse, ApiExternalChart, ApiExternalChartEntry, ApiExternalCharts } from '@/types/music'
import type { Track } from '@/types/music'
import { API_PREFIX, http } from './http'
import { mapTrack } from './catalog'
import { ApiChartsResponseContract, ApiExternalChartsContract } from './api-contracts'

export type MusicChart = Omit<ApiChart, 'tracks'> & { tracks: Track[] }
export type ExternalSource = 'netease' | 'qq'
export type ExternalChartEntry = Omit<ApiExternalChartEntry, 'track'> & { track: Track | null }
export type ExternalChart = Omit<ApiExternalChart, 'tracks'> & { tracks: ExternalChartEntry[] }

/** Preserve server ranking and empty charts; never fill them with unrelated tracks. */
export async function getCharts(genre?: string): Promise<MusicChart[]> {
  const result = await http.get<ApiChartsResponse>(`${API_PREFIX}/charts${genre ? `?genre=${encodeURIComponent(genre)}` : ''}`, ApiChartsResponseContract, false)
  return result.items.map(chart => ({ ...chart, tracks: chart.tracks.map(mapTrack) }))
}
export async function getExternalCharts(source: ExternalSource): Promise<ExternalChart[]> {
  const result = await http.get<ApiExternalCharts>(`${API_PREFIX}/charts/external?source=${source}`, ApiExternalChartsContract, false, 20000)
  return result.items.map(chart => ({ ...chart, tracks: chart.tracks.map(entry => ({
    ...entry, track: entry.track ? mapTrack(entry.track) : null,
  })) }))
}
const keys: Record<string, [string, string]> = {
  'weekly-plays': ['chartsPage.weeklyTitle', 'chartsPage.weeklyHint'],
  favorites: ['chartsPage.favoritesTitle', 'chartsPage.favoritesHint'],
  'all-time-plays': ['chartsPage.allTimeTitle', 'chartsPage.allTimeHint'],
  'new-arrivals': ['chartsPage.arrivalsTitle', 'chartsPage.arrivalsHint'],
}
export function chartLabel(chart: MusicChart, t: (key: string) => string, description = false): string {
  const pair = keys[chart.id]
  return pair ? t(pair[description ? 1 : 0]) : description ? chart.description : chart.title
}
