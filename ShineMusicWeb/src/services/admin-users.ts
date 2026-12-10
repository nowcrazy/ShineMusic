/**
 * 管理端用户服务：用户列表检索、角色管理、新建用户、重置密码、禁用/启用。
 *
 * 对齐后端 /api/v1/admin/users（仅管理员）：
 * - GET  /admin/users?query=&page=&pageSize=  用户分页列表
 * - POST /admin/users                         新建用户并授予初始角色（user/tempadmin/admin）
 * - POST /admin/users/{id}/role               修改角色（user/tempadmin/admin，互斥）
 * - POST /admin/users/{id}/reset-password     重置密码（并解除锁定、吊销刷新令牌）
 * - POST /admin/users/{id}/lock               禁用账号
 * - POST /admin/users/{id}/unlock             解除禁用
 */
import { API_PREFIX, http } from './http'
import { ApiAdminUserItemContract, contract } from '@/types/api.validation.generated'

const adminUserListContract = contract.object<AdminUserList>({
  items: { contract: contract.array(ApiAdminUserItemContract) },
  page: { contract: contract.number }, pageSize: { contract: contract.number }, total: { contract: contract.number },
})
const roleResultContract = contract.object<{ id: string; role: string; tempAdminUntilUtc: string | null }>({
  id: { contract: contract.string }, role: { contract: contract.string },
  tempAdminUntilUtc: { contract: contract.nullable(contract.string) },
})
const resetResultContract = contract.object<{ id: string; reset: boolean }>({
  id: { contract: contract.string }, reset: { contract: contract.boolean },
})
const lockResultContract = contract.object<{ id: string; locked: boolean }>({
  id: { contract: contract.string }, locked: { contract: contract.boolean },
})

/** 内置角色：user 普通用户 / tempadmin 临时管理员（3 天）/ admin 管理员 */
export type AdminRole = 'user' | 'tempadmin' | 'admin'

export interface AdminUserItem {
  id: string
  email: string | null
  userName: string | null
  displayName: string
  roles: string[]
  /** 临时管理员有效期截止（ISO UTC）；仅 tempadmin 有值 */
  tempAdminUntilUtc: string | null
  createdAtUtc: string
  lockoutEnabled: boolean
  lockoutEnd: string | null
  accessFailedCount: number
  isLockedOut: boolean
}

export interface AdminUserList {
  items: AdminUserItem[]
  page: number
  pageSize: number
  total: number
}

/** 新建用户入参：邮箱/用户名/昵称/密码 + 初始角色。 */
export interface AdminCreateUserRequest {
  email: string
  userName: string
  displayName: string
  password: string
  role: AdminRole
}

/** 用户分页列表（query 模糊匹配邮箱/用户名/昵称）。 */
export function getAdminUsers(query?: string, page = 1, pageSize = 20): Promise<AdminUserList> {
  const params = new URLSearchParams()
  if (query?.trim()) params.set('query', query.trim())
  params.set('page', String(page))
  params.set('pageSize', String(pageSize))
  return http.get<AdminUserList>(`${API_PREFIX}/admin/users?${params.toString()}`, adminUserListContract)
}

/** 管理员新建用户并授予初始角色（等价于 --create-admin 的在线版，无需停服）。 */
export async function createUser(req: AdminCreateUserRequest): Promise<void> {
  await http.post(`${API_PREFIX}/admin/users`, roleResultContract, req)
}

/** 修改用户角色（互斥替换）；tempadmin 自修改起 3 天内视同管理员，到期自动降级为普通用户。 */
export async function setUserRole(userId: string, role: AdminRole): Promise<void> {
  await http.post(`${API_PREFIX}/admin/users/${userId}/role`, roleResultContract, { role })
}

/** 重置用户密码（同时解除锁定并吊销全部刷新令牌，强制重新登录）。 */
export async function resetUserPassword(userId: string, newPassword: string): Promise<void> {
  await http.post(`${API_PREFIX}/admin/users/${userId}/reset-password`, resetResultContract, { newPassword })
}

/** 禁用账号（长期锁定 + 吊销刷新令牌）。 */
export async function lockUser(userId: string): Promise<void> {
  await http.post(`${API_PREFIX}/admin/users/${userId}/lock`, lockResultContract)
}

/** 解除禁用/锁定。 */
export async function unlockUser(userId: string): Promise<void> {
  await http.post(`${API_PREFIX}/admin/users/${userId}/unlock`, lockResultContract)
}
