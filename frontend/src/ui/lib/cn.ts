/**
 * 类名合并（shadcn/ui 的 `cn()` 语义，零依赖实现）。
 *
 * 与 tailwind-merge 不同，这里不做「冲突类消除」—— 项目用 SCSS + BEM，
 * 同一个元素上的两个变体类（`ui-button--default` / `ui-button--sm`）本就
 * 互不覆盖。所以只做三件事：拍平嵌套数组、丢掉假值、用空格拼接。
 */

export type ClassValue =
  | string
  | number
  | null
  | undefined
  | false
  | Record<string, boolean | null | undefined>
  | ClassValue[]

/** 把 className 的各种写法拍平成一条字符串。 */
export function cn(...inputs: ClassValue[]): string {
  const out: string[] = []

  const walk = (value: ClassValue): void => {
    if (value === null || value === undefined || value === false || value === "") return

    if (typeof value === "string" || typeof value === "number") {
      out.push(String(value))
      return
    }

    if (Array.isArray(value)) {
      for (const item of value) walk(item)
      return
    }

    if (typeof value === "object") {
      for (const [key, on] of Object.entries(value)) {
        if (on) out.push(key)
      }
    }
  }

  for (const input of inputs) walk(input)

  return out.join(" ")
}
