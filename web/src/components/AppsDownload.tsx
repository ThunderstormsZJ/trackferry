import { useEffect, useState } from 'react';
import { api } from '../api';

/**
 * 下载页：电视应用、安卓应用、飞牛应用包。
 *
 * 链接按服务器自己的版本拼——发布时资产名里带版本号，所以不能写死 latest。
 * 拿不到版本就先不显示，免得点出 404。
 */
export function AppsDownload() {
  const [version, setVersion] = useState('');

  useEffect(() => {
    api.session().then((s) => setVersion(s.build?.version ?? '')).catch(() => {});
  }, []);

  if (!version) return null;
  const base = `https://github.com/madrays/trackferry/releases/download/v${version}`;
  const items = [
    {
      title: '安卓手机',
      note: '独立的应用，没有地址栏，后台播放在服务里跑',
      file: `trackferry-app-${version}-arm64.apk`,
      hint: 'arm64 · 约 3 MB',
    },
    {
      title: '电视盒子',
      note: '在大屏上看曲库、搜索，也能把音箱的歌接到电视',
      file: `trackferry-tv-${version}-android-arm64-v8a.apk`,
      hint: 'arm64 · 32 位盒子用 armeabi-v7a',
    },
    {
      title: '飞牛 NAS',
      note: '在应用中心里装，不用 Docker，也不需要写配置文件',
      file: `trackferry-${version}-fnos.fpk`,
      hint: 'x86_64 与 ARM 同一个包',
    },
  ];

  return (
    <section className="apps-dl">
      <div>
        <b>下载应用</b>
        <small>手机和电视的客户端；已经能打开这个页面，说明服务器本身跑起来了。</small>
      </div>
      <ul>
        {items.map((it) => (
          <li key={it.file}>
            <a href={`${base}/${it.file}`} target="_blank" rel="noreferrer">
              <span>
                <b>{it.title}</b>
                <small>{it.note}</small>
              </span>
              <em>{it.hint}</em>
            </a>
          </li>
        ))}
      </ul>
      <small className="apps-dl-note">
        版本 {version}。装在手机上第一次打开会让你填一次这台 NAS 的地址，之后直接进。
      </small>
    </section>
  );
}
