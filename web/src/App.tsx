import SiteOnboarding from './SiteOnboarding';

export default function App() {
  return (
    <main className="page">
      <header className="page-header">
        <p className="eyebrow">TokenFee</p>
        <h1>站点接入</h1>
        <p className="lead">
          接入一个上游站点，并配置该站点的默认结算汇率（1 USD 兑 CNY）。
        </p>
      </header>
      <SiteOnboarding />
    </main>
  );
}
