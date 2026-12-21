import "@videojs/html/video/skin"
import { VideoSkinElement } from "@videojs/html/video"
import markup from "./video-skin.html?raw"

const template = document.createElement("template")
template.innerHTML = markup

class OpenListVideoSkin extends VideoSkinElement {
  static override template = template
}

if (!customElements.get("ol-video-skin")) {
  customElements.define("ol-video-skin", OpenListVideoSkin)
}
