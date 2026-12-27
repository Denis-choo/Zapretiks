// Private standalone Apps Script, owned by the sender. No public web deployment.
// Configure the URL and publishable key from your project. Never use a service key.
const API_ROOT = 'https://your-project.supa.tatnet.cloud/';
const CLIENT_KEY = 'sb_publishable_your_key';

function setupZapretiks() {
  const properties = PropertiesService.getScriptProperties();
  let secret = properties.getProperty('ZAPRETIKS_WORKER');
  if (!secret) {
    secret = (Utilities.getUuid() + Utilities.getUuid()).replace(/-/g, '');
    properties.setProperty('ZAPRETIKS_WORKER', secret);
  }
  const digest = Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, secret, Utilities.Charset.UTF_8);
  console.log('ID ' + digest.map(b => ('0' + ((b + 256) % 256).toString(16)).slice(-2)).join(''));
  if (!ScriptApp.getProjectTriggers().some(t => t.getHandlerFunction() === 'dispatchZapretiks')) {
    ScriptApp.newTrigger('dispatchZapretiks').timeBased().everyMinutes(1).create();
  }
}

function callQueue_(secret, results) {
  const response = UrlFetchApp.fetch(API_ROOT + 'rest/v1/rpc/zapretiks_mail', {
    method: 'post',
    headers: {apikey: CLIENT_KEY, Accept: 'application/json'},
    contentType: 'application/json',
    payload: JSON.stringify(results ? {worker_key: secret, results: results} : {worker_key: secret}),
    followRedirects: false, muteHttpExceptions: true
  });
  const status = response.getResponseCode();
  if (status !== 200) {
    // Never log a request, secret, message body or address.
    const raw = response.getContentText();
    let code = /<html/i.test(raw) ? 'HTML' : 'gateway';
    try {
      const problem = JSON.parse(raw);
      if (/^[A-Z0-9_]{3,30}$/.test(problem.code)) code = problem.code;
      if (/region|country|geograph/i.test(problem.message)) code = 'region';
    } catch (_) {}
    throw new Error('Почтовая очередь недоступна, HTTP ' + status + ' (' + code + ')');
  }
  return JSON.parse(response.getContentText());
}

function dispatchZapretiks() {
  const lock = LockService.getScriptLock();
  if (!lock.tryLock(500)) return;
  try {
    const secret = PropertiesService.getScriptProperties().getProperty('ZAPRETIKS_WORKER');
    if (!secret) throw new Error('Сначала запустите setupZapretiks');
    let remaining = MailApp.getRemainingDailyQuota();
    if (remaining < 1) return;
    const batch = callQueue_(secret, null);
    if (!batch.length) return;
    const receipts = [];
    for (const job of batch) {
      let sent = false;
      if (remaining && /^[0-9]{6}$/.test(job.code)
          && /^[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)+$/i.test(job.email)
          && ['register', 'reset'].includes(job.purpose)) {
        const purpose = job.purpose === 'register' ? 'Подтверждение регистрации' : 'Восстановление пароля';
        try {
          MailApp.sendEmail({name: 'Zapretiks', to: job.email, subject: 'Zapretiks — ' + purpose,
            body: purpose + ' в Zapretiks.\n\nВаш код — ' + job.code +
              '\n\nКод действует 10 минут. Если вы не запрашивали код, просто проигнорируйте письмо.'});
          remaining--;
          sent = true;
        } catch (_) {
          console.warn('Не удалось отправить письмо. Повторите запрос из приложения.');
        }
      }
      receipts.push({ticket: job.ticket, sent: sent});
    }
    callQueue_(secret, receipts);
  } finally {
    lock.releaseLock();
  }
}
