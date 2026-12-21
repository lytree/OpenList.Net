export function stageLabels(locale: string) {
  return locale === "zh"
    ? { prev: "上一集", next: "下一集", comments: "弹幕", settings: "弹幕设置", theater: "宽屏", exitTheater: "退出宽屏", web: "网页全屏", exitWeb: "退出网页全屏" }
    : { prev: "Previous", next: "Next", comments: "Danmaku", settings: "Danmaku settings", theater: "Theater", exitTheater: "Exit theater", web: "Web fullscreen", exitWeb: "Exit web fullscreen" }
}
