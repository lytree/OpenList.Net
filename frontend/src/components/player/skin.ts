export function stageLabels(locale: string) {
  return locale === "zh"
    ? { prev: "上一集", next: "下一集", comments: "弹幕", settings: "弹幕设置", theater: "宽屏" }
    : { prev: "Previous", next: "Next", comments: "Danmaku", settings: "Danmaku settings", theater: "Theater" }
}
