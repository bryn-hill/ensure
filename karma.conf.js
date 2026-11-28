// Shared Karma config for every library. Headless Chromium in CI: CHROME_BIN points at the browser.
module.exports = function (config) {
  config.set({
    frameworks: ['jasmine'],
    plugins: [require('karma-jasmine'), require('karma-chrome-launcher')],
    browsers: ['ChromeHeadlessCI'],
    customLaunchers: {
      ChromeHeadlessCI: { base: 'ChromeHeadless', flags: ['--no-sandbox', '--disable-gpu', '--disable-dev-shm-usage'] },
    },
    reporters: ['progress'],
    singleRun: true,
    restartOnFileChange: false,
  });
};
