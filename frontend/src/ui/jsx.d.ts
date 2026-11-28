import "vue"

/**
 * TSX 下在组件上直接写 DOM 事件的类型许可。
 *
 * 为什么需要：`defineComponent` 的 props 是严格声明的，vue-jsx 在检查 `<UiTag onClick={…}>`
 * 时会拿 props 逐项比对，`onClick` 不在 props 里就报错。Element Plus 的组件能通过，
 * 是因为它的 props 类型带了宽松签名 —— 迁移到自研组件后这个差异会一次性暴露几百处。
 *
 * 这里只放开「事件处理器」这一类，其余属性仍然严格检查：拼错 prop 名照样报错，
 * 这是比 `[key: string]: any` 更有价值的部分。
 */
declare module "vue" {
  interface ComponentCustomProps {
    [key: `on${string}`]: ((...args: never[]) => unknown) | undefined
  }
}
