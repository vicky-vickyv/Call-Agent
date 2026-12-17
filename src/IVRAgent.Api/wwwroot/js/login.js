const loginInput = document.getElementById('login');
const passwordInput = document.getElementById('password');
const rememberMe = document.getElementById('rememberMe');
const errorBox = document.getElementById('error');
const form = document.getElementById('loginForm');
const submit = document.getElementById('submit');
const submitLabel = document.getElementById('submitLabel');
const toggle = document.getElementById('togglePassword');

function showError(message) {
  errorBox.hidden = !message;
  errorBox.textContent = message || '';
}

function setSubmitLabel(text) {
  if (submitLabel) submitLabel.textContent = text;
  else submit.textContent = text;
}

toggle.addEventListener('click', () => {
  const show = passwordInput.type === 'password';
  passwordInput.type = show ? 'text' : 'password';
  toggle.textContent = show ? 'Hide' : 'Show';
  toggle.setAttribute('aria-pressed', String(show));
  toggle.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
});

fetch('/api/auth/session', { cache: 'no-store', credentials: 'same-origin' })
  .then(r => r.ok ? r.json() : null)
  .then(s => { if (s && s.authenticated) location.replace(s.home || '/dashboard'); })
  .catch(() => {});

form.addEventListener('submit', async event => {
  event.preventDefault();
  showError('');
  const login = loginInput.value.trim();
  const password = passwordInput.value;
  if (!login || !password) {
    showError('Enter your email or username and password.');
    return;
  }
  submit.disabled = true;
  setSubmitLabel('Signing in…');
  try {
    const response = await fetch('/api/auth/login', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ login, password, rememberMe: rememberMe.checked }),
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) {
      showError(body.error || 'Invalid email/username or password.');
      return;
    }
    location.replace(body.redirect || '/dashboard');
  } catch {
    showError('Sign-in could not reach the server. Try again.');
  } finally {
    submit.disabled = false;
    setSubmitLabel('Sign In');
  }
});
