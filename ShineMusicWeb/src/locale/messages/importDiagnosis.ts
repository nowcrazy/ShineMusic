export const importDiagnosisMessages = {
  'zh-CN': { importReview: { diagnosis: {
    title: '本次逐曲诊断', local: '本地判断', audio: '音频状态', action: '本次动作', score: '分数', filled: '已补字段', missing: '仍缺字段', skipped: '跳过原因', evidence: '来源与候选', sources: '来源', candidates: '候选', error: '原始错误码',
    localReason: { hash: '文件哈希命中', mapping: '已核验映射命中', identity: '曲目身份已核验', no_match: '本地未命中', ambiguous: '存在多个候选', identity_conflict: '曲目身份冲突', release_conflict: '发行版本冲突' },
    audioStatus: { playable: '本地音频可播放', missing: '缺少音频', unavailable: '音频暂不可用', quality_low: '本地音质不足', original_required: '需要核验原件', unknown: '音频状态未知' },
    actionValue: { filled: '已补充资料', pending_review: '等待审核', published: '已发布入库', skipped: '已跳过', failed: '处理失败' },
  } } },
  en: { importReview: { diagnosis: {
    title: 'Per-track diagnosis', local: 'Local match', audio: 'Audio status', action: 'Action', score: 'Score', filled: 'Filled fields', missing: 'Still missing', skipped: 'Skipped', evidence: 'Sources and candidates', sources: 'Sources', candidates: 'Candidates', error: 'Raw error code',
    localReason: { hash: 'File hash matched', mapping: 'Verified mapping matched', identity: 'Track identity verified', no_match: 'No local match', ambiguous: 'Multiple candidates', identity_conflict: 'Track identity conflict', release_conflict: 'Release version conflict' },
    audioStatus: { playable: 'Local audio is playable', missing: 'Audio missing', unavailable: 'Audio temporarily unavailable', quality_low: 'Local audio quality is low', original_required: 'Original requires verification', unknown: 'Audio status unknown' },
    actionValue: { filled: 'Metadata filled', pending_review: 'Awaiting review', published: 'Published', skipped: 'Skipped', failed: 'Failed' },
  } } },
  ja: { importReview: { diagnosis: {
    title: '曲ごとの診断', local: 'ローカル照合', audio: '音声状態', action: '処理', score: 'スコア', filled: '補完項目', missing: '不足項目', skipped: 'スキップ理由', evidence: 'ソースと候補', sources: 'ソース', candidates: '候補', error: 'エラーコード',
    localReason: { hash: 'ファイルハッシュ一致', mapping: '検証済みマッピング一致', identity: '曲の同一性を確認', no_match: 'ローカル候補なし', ambiguous: '候補が複数', identity_conflict: '曲の同一性に不一致', release_conflict: 'リリース版に不一致' },
    audioStatus: { playable: 'ローカル音源を再生可能', missing: '音源がありません', unavailable: '音源を一時的に利用できません', quality_low: '音質が低い', original_required: '原本の確認が必要', unknown: '音源状態不明' },
    actionValue: { filled: 'メタデータを補完', pending_review: '審査待ち', published: '公開済み', skipped: 'スキップ', failed: '失敗' },
  } } },
}
