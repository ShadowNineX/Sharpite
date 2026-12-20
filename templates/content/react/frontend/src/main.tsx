import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import './styles/app.css';

const app = document.getElementById('app');
if (!app) throw new Error('The React app root is missing.');

createRoot(app).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
