/**
 * 变体解析（shadcn/ui 的 `cva()` 语义，零依赖实现）。
 *
 * 一个组件 = base 类 + 若干「变体维度 × 取值」类 + 若干组合类。
 * 之所以不引 class-variance-authority，是因为这套项目只需要
 * 「按 props 挑一组预置类名」，不需要 tailwind 的冲突消除能力。
 *
 *   const button = variants({
 *     base: "ui-button",
 *     variants: {
 *       variant: { default: "ui-button--default", ghost: "ui-button--ghost" },
 *       size: { sm: "ui-button--sm", md: "ui-button--md" },
 *     },
 *     defaultVariants: { variant: "default", size: "md" },
 *   })
 *   button({ variant: "ghost" }) // => "ui-button ui-button--ghost ui-button--md"
 */

import { cn, type ClassValue } from "./cn"

/** 变体表：维度名 → (取值 → 类名)。取值表里允许写 undefined，表示「该取值不额外加类」。 */
export type VariantMap = Record<string, Record<string, string | undefined>>

/** 调用方传入的变体选择；每个维度都可省略。 */
export type VariantSelection<V extends VariantMap> = {
  [K in keyof V]?: keyof V[K] & string
}

/** 组合变体：只有列出的维度全部命中时才追加 class。 */
export type CompoundVariant<V extends VariantMap> = { class?: string } & {
  [K in keyof V]?: keyof V[K] & string
}

export interface VariantsConfig<V extends VariantMap> {
  /** 所有形态共用的基类。 */
  base?: string
  variants: V
  /** 缺省取值；调用方未传时使用。 */
  defaultVariants?: VariantSelection<V>
  compoundVariants?: CompoundVariant<V>[]
}

/** 生成一个「props → className」的解析函数。 */
export function variants<V extends VariantMap>(config: VariantsConfig<V>) {
  const { base, variants: map, defaultVariants, compoundVariants = [] } = config

  return (props: (VariantSelection<V> & { class?: ClassValue }) | undefined = {}): string => {
    const chosen: Record<string, string | undefined> = {}
    // 变体键只存在于运行时（Object.keys），所以这里退化成字符串索引。
    const source = (props ?? {}) as Record<string, unknown>
    const defaults = defaultVariants as Record<string, unknown> | undefined

    for (const key of Object.keys(map)) {
      const value = source[key] ?? defaults?.[key]
      chosen[key] = value === undefined || value === null ? undefined : String(value)
    }

    const classes: ClassValue[] = [base]

    for (const [key, value] of Object.entries(chosen)) {
      if (!value) continue
      classes.push(map[key]?.[value])
    }

    for (const compound of compoundVariants) {
      const matched = Object.entries(compound)
        .filter(([key]) => key !== "class")
        .every(([key, value]) => chosen[key] === value)

      if (matched) classes.push(compound.class)
    }

    classes.push(props?.class)

    return cn(...classes)
  }
}
