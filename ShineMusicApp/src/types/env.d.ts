/**
 * 构建期常量声明：由 vite.config.ts 的 define 注入。
 * 服务器地址来自 config/hosts.json 或显式指定的发布地址。
 */
declare const __SM_API_BASE__: string
declare const __SM_REQUIRE_HTTPS__: boolean

/** manifest.json 已配置 Android 音乐通知插件时才启用原生桥探测。 */
declare const __SM_MUSIC_NOTIFICATION_ENABLED__: boolean
