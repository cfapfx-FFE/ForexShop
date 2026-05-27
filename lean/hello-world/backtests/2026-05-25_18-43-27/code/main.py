from AlgorithmImports import *


class HelloWorldEurUsdM15(QCAlgorithm):
    def initialize(self):
        self.set_start_date(2014, 5, 5)
        self.set_end_date(2014, 5, 15)
        self.set_cash(100_000)

        self.set_brokerage_model(BrokerageName.OANDA_BROKERAGE, AccountType.MARGIN)

        eurusd = self.add_forex("EURUSD", Resolution.MINUTE, Market.OANDA)
        self.symbol = eurusd.symbol

        self.consolidator = QuoteBarConsolidator(timedelta(minutes=15))
        self.consolidator.data_consolidated += self.on_m15
        self.subscription_manager.add_consolidator(self.symbol, self.consolidator)

        self.bar_count = 0

    def on_m15(self, sender, bar: QuoteBar) -> None:
        self.bar_count += 1
        self.log(f"M15 #{self.bar_count} {bar.end_time} O={bar.open} H={bar.high} L={bar.low} C={bar.close}")

        if not self.portfolio.invested:
            self.set_holdings(self.symbol, 0.10)

    def on_end_of_algorithm(self) -> None:
        self.log(f"Done. Saw {self.bar_count} M15 bars.")
