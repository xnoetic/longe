// 抢在页面画出来之前决定：要动效，还是照系统设置安静地排下来。主脚本没跑起来时，四秒后也把标题亮出来。
document.documentElement.classList.add(matchMedia('(prefers-reduced-motion: reduce)').matches ? 'still' : 'live');
setTimeout(() => document.getElementById('top')?.classList.add('said'), 4000);
