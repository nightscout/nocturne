// The words for the watch and the settings page when there is no reading, or it is not updating.

var nocturne = require('./nocturne');

var Notice = Object.freeze({
  None: '',
  NoServer: 'Enter your Nocturne server in the watchface settings',
  NoReadings: 'Nocturne has no glucose readings',
  Unreachable: 'Cannot connect to Nocturne',
  SignInRefused: 'Sign-in refused. Save the settings to try again.',
  ServerError: 'Nocturne error '
});

function noticeFor(error) {
  return error instanceof nocturne.HttpError ? Notice.ServerError + error.status : Notice.Unreachable;
}

module.exports = { Notice: Notice, noticeFor: noticeFor };
