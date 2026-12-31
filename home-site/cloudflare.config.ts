// longe.io 的发布目标：一个只放静态文件的 Worker。名字和域名只在这里写，由 scripts/deploy.sh 读。
export default {
  worker: {
    name: 'longe-home',
    compatibilityDate: '2026-11-17',
    domains: ['longe.io', 'www.longe.io'],
    workersDev: false,
    previewUrls: false,
    assets: { notFoundHandling: '404-page' },
  },
}
